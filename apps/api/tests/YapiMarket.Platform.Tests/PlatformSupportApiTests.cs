using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application;
using YapiMarket.Application.Support;
using YapiMarket.Domain.Support;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.Infrastructure.Support;
using YapiMarket.Platform.Api;
using YapiMarket.Platform.Infrastructure;
using YapiMarket.TestSupport;

namespace YapiMarket.Platform.Tests;

/// <summary>ADR-057 P3 S3: the support operations of platform-openapi.yaml 0.2.0 over a throwaway LocalDB database (never YapiMarket_Dev).</summary>
[Trait("Category", "LocalDb")]
public sealed class PlatformSupportApiTests : IClassFixture<PlatformDbFixture>, IAsyncLifetime
{
    private const string Root = "/api/platform/v1/support-requests";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly HashSet<string> AllowedKeys =
    [
        "items", "nextCursor", "supportRequestId", "number", "category", "priority", "title", "status", "requesterDisplayName", "requesterRoles", "createdAt", "updatedAt",
        "etag", "clientChannel", "appVersion", "route", "lastTraceId", "messages", "events", "messageId", "authorRealm", "authorDisplayName", "isOwn", "body", "eventId",
        "eventType", "fromStatus", "toStatus", "fromPriority", "toPriority", "actorRealm", "actorDisplayName", "traceId", "occurredAt",
    ];

    private readonly PlatformDbFixture _fx;
    private PlatformFactory _factory = null!;

    public PlatformSupportApiTests(PlatformDbFixture fx) => _fx = fx;

    public ValueTask InitializeAsync()
    {
        _factory = new PlatformFactory(_fx.Db.ConnectionString, _fx.Time);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    // ---------- helpers ----------

    private sealed record Seed(Guid RequestId, Guid RequesterId, string RequesterUserName);

    private async Task<Seed> SeedAsync(string status = "OPEN", string priority = "NORMAL", DateTimeOffset? updatedAt = null)
    {
        var userName = "company.req." + Guid.NewGuid().ToString("N")[..10];
        await using var ctx = _fx.Db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, userName, ct: Ct);
        var id = Guid.NewGuid();
        var at = updatedAt ?? DateTimeOffset.UtcNow;
        ctx.Add(new SupportRequestRow
        {
            Id = id, RequesterUserId = user.Id, RequesterDisplayName = "Ali Veli", RequesterRoles = "Manager,Purchasing", Category = "ERROR", Priority = priority, Title = "Sayfa acilmiyor",
            Status = status, CreatedAt = at, UpdatedAt = at, Route = "/stok/:id", AppVersion = "0.5.23", LastTraceId = "00-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-bbbbbbbbbbbbbbbb-01",
        });
        await ctx.SaveChangesAsync(Ct);
        ctx.Add(new SupportMessageRow { RequestId = id, AuthorRealm = "COMPANY", AuthorUserId = user.Id, AuthorDisplayName = "Ali Veli", Body = "merhaba", CreatedAt = at });
        ctx.Add(new SupportEventRow { RequestId = id, EventType = "CREATED", ToStatus = "OPEN", ActorRealm = "COMPANY", ActorUserId = user.Id, ActorDisplayName = "Ali Veli", OccurredAt = at });
        await ctx.SaveChangesAsync(Ct);
        return new Seed(id, user.Id, userName);
    }

    private async Task<PClient> AgentAsync(string? name = null)
    {
        name ??= await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(name, PlatformDbFixture.Strong);
        return c;
    }

    private static string Etag(int version) => PlatformSupportEndpoints.Etag(version);

    private async Task<HttpResponseMessage> PostAsync(PClient c, string path, object? body, string? ifMatch = null, bool xsrf = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = System.Net.Http.Json.JsonContent.Create(body ?? new { }) };
        if (xsrf && c.Xsrf is not null) request.Headers.TryAddWithoutValidation(PlatformConstants.XsrfHeaderName, c.Xsrf);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await c.Http.SendAsync(request, Ct);
    }

    private static async Task ProblemAsync(HttpResponseMessage r, HttpStatusCode status, string code)
    {
        Assert.Equal(status, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        Assert.Equal(code, (await PClient.JsonAsync(r)).GetProperty("code").GetString());
    }

    private async Task<(int Version, string Status, string Priority)> RequestAsync(Guid id)
    {
        await using var ctx = _fx.Db.CreateContext();
        var r = await ctx.SupportRequests.AsNoTracking().SingleAsync(x => x.Id == id, Ct);
        return (r.Version, r.Status, r.Priority);
    }

    private async Task<List<SupportEventRow>> EventsAsync(Guid id)
    {
        await using var ctx = _fx.Db.CreateContext();
        return await ctx.SupportEvents.AsNoTracking().Where(e => e.RequestId == id).OrderBy(e => e.Id).ToListAsync(Ct);
    }

    private static void CollectKeys(JsonElement e, HashSet<string> keys)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    keys.Add(p.Name);
                    CollectKeys(p.Value, keys);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray()) CollectKeys(item, keys);
                break;
        }
    }

    // ---------- privacy ----------

    [Fact]
    public async Task No_response_carries_a_requester_or_agent_id_a_user_name_or_any_key_outside_the_contract()
    {
        var name = await _fx.NewAgentAsync();
        var agent = await _fx.UserAsync(name);
        var c = await AgentAsync(name);
        var s = await SeedAsync(updatedAt: DateTimeOffset.UtcNow.AddDays(1)); // newest first: always on the first list page
        var texts = new List<string>();

        async Task<JsonElement> Read(HttpResponseMessage r, HttpStatusCode expected)
        {
            Assert.Equal(expected, r.StatusCode);
            var text = await r.Content.ReadAsStringAsync(Ct);
            texts.Add(text);
            return JsonDocument.Parse(text).RootElement.Clone();
        }

        // a second company user who wrote a message and an event (not the requester) and a second agent who acted before the first one reads
        var otherName = "company.other." + Guid.NewGuid().ToString("N")[..10];
        Guid otherId;
        await using (var ctx = _fx.Db.CreateContext())
        {
            otherId = (await AuthTestData.AddUserAsync(ctx, otherName, ct: Ct)).Id;
            ctx.Add(new SupportMessageRow { RequestId = s.RequestId, AuthorRealm = "COMPANY", AuthorUserId = otherId, AuthorDisplayName = "Veli Can", Body = "ben de gordum", CreatedAt = DateTimeOffset.UtcNow });
            ctx.Add(new SupportEventRow { RequestId = s.RequestId, EventType = "STATUS_CHANGED", FromStatus = "OPEN", ToStatus = "OPEN", ActorRealm = "COMPANY", ActorUserId = otherId, ActorDisplayName = "Veli Can", OccurredAt = DateTimeOffset.UtcNow });
            await ctx.SaveChangesAsync(Ct);
        }

        var list = await Read(await c.Http.GetAsync(Root + "?pageSize=100", Ct), HttpStatusCode.OK);
        Assert.Equal(s.RequestId, list.GetProperty("items")[0].GetProperty("supportRequestId").GetGuid());

        var secondName = await _fx.NewAgentAsync();
        var second = await _fx.UserAsync(secondName);
        var c2 = await AgentAsync(secondName);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(c2, $"{Root}/{s.RequestId}/messages", new { body = "ikinci ajan" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(c2, $"{Root}/{s.RequestId}/priority", new { priority = "LOW" }, Etag((await RequestAsync(s.RequestId)).Version))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c2.Http.GetAsync($"{Root}/{s.RequestId}", Ct)).StatusCode);

        // problem bodies are scanned too (404, 400, 428, 409, 401)
        var problems = new List<string>();
        foreach (var r in new[]
        {
            await c.Http.GetAsync($"{Root}/{Guid.NewGuid()}", Ct),
            await c.Http.GetAsync(Root + "/bad", Ct),
            await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "RESOLVED" }),
            await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "OPEN" }, Etag(999)),
            await PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = "" }),
            await _factory.NewClient().Http.GetAsync($"{Root}/{s.RequestId}", Ct),
        })
        {
            Assert.False(r.IsSuccessStatusCode);
            problems.Add(await r.Content.ReadAsStringAsync(Ct));
        }

        var detail = await Read(await c.Http.GetAsync($"{Root}/{s.RequestId}", Ct), HttpStatusCode.OK);
        Assert.Equal("Ali Veli", detail.GetProperty("requesterDisplayName").GetString());
        Assert.Equal(["Manager", "Purchasing"], detail.GetProperty("requesterRoles").EnumerateArray().Select(x => x.GetString()).ToArray());
        await Read(await PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = "Bakıyoruz" }), HttpStatusCode.Created);
        var tag = Etag((await RequestAsync(s.RequestId)).Version);
        await Read(await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "IN_PROGRESS" }, tag), HttpStatusCode.OK);
        tag = Etag((await RequestAsync(s.RequestId)).Version);
        var last = await Read(await PostAsync(c, $"{Root}/{s.RequestId}/priority", new { priority = "HIGH" }, tag), HttpStatusCode.OK);

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in texts) CollectKeys(JsonDocument.Parse(t).RootElement, keys);
        Assert.Empty(keys.Except(AllowedKeys));
        Assert.Equal(2, last.GetProperty("messages").EnumerateArray().Count(m => m.GetProperty("authorRealm").GetString() == "PLATFORM"));
        Assert.Contains(last.GetProperty("messages").EnumerateArray(), m => m.GetProperty("authorDisplayName").GetString() == "Veli Can");
        var problemKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in problems) CollectKeys(JsonDocument.Parse(t).RootElement, problemKeys);
        Assert.Empty(problemKeys.Except(["type", "title", "status", "detail", "instance", "traceId", "code", "errors", "id", "If-Match", "body", "status"]));
        texts.AddRange(problems);
        Assert.Contains(last.GetProperty("messages").EnumerateArray(), m => m.GetProperty("authorRealm").GetString() == "PLATFORM" && m.GetProperty("isOwn").GetBoolean());

        foreach (var text in texts)
        {
            foreach (var userName in new[] { s.RequesterUserName, otherName })
            {
                Assert.DoesNotContain(userName, text, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var format in new[] { "D", "N" })
            {
                foreach (var id in new[] { s.RequesterId, otherId, agent.Id, second.Id })
                {
                    Assert.DoesNotContain(id.ToString(format), text, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    // ---------- pipeline ----------

    [Fact]
    public async Task Every_support_operation_needs_a_session_csrf_and_a_changed_password_and_unknown_routes_are_404_and_known_routes_405()
    {
        var s = await SeedAsync();
        var anonymous = _factory.NewClient();
        await ProblemAsync(await anonymous.Http.GetAsync(Root, Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAsync(await anonymous.Http.GetAsync($"{Root}/{s.RequestId}", Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAsync(await PostAsync(anonymous, $"{Root}/{s.RequestId}/messages", new { body = "x" }), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");

        var c = await AgentAsync();
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = "x" }, xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "RESOLVED" }, Etag(1), xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/priority", new { priority = "LOW" }, Etag(1), xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");

        var gated = _factory.NewClient();
        await gated.SignInAsync(await _fx.NewAgentAsync(mustChange: true), PlatformDbFixture.Strong);
        await ProblemAsync(await gated.Http.GetAsync(Root, Ct), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
        await ProblemAsync(await gated.Http.GetAsync($"{Root}/{s.RequestId}", Ct), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
        await ProblemAsync(await PostAsync(gated, $"{Root}/{s.RequestId}/messages", new { body = "x" }), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");

        var del = new HttpRequestMessage(HttpMethod.Delete, $"{Root}/{s.RequestId}");
        del.Headers.TryAddWithoutValidation(PlatformConstants.XsrfHeaderName, c.Xsrf);
        var wrongMethod = await c.Http.SendAsync(del, Ct);
        await ProblemAsync(wrongMethod, HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");
        Assert.Equal("GET", Assert.Single(wrongMethod.Content.Headers.Allow));
        await ProblemAsync(await c.Http.GetAsync($"{Root}/{s.RequestId}/status", Ct), HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");
        await ProblemAsync(await c.Http.GetAsync(Root + "-nope", Ct), HttpStatusCode.NotFound, "NOT_FOUND");
    }

    [Fact]
    public async Task Bad_ids_and_unknown_ids_are_400_and_404_and_bad_bodies_are_400_without_echoing_values()
    {
        var c = await AgentAsync();
        var s = await SeedAsync();
        await ProblemAsync(await c.Http.GetAsync(Root + "/not-a-guid", Ct), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await ProblemAsync(await c.Http.GetAsync($"{Root}/{Guid.NewGuid()}", Ct), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAsync(await PostAsync(c, $"{Root}/{Guid.NewGuid()}/messages", new { body = "x" }), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAsync(await PostAsync(c, $"{Root}/{Guid.NewGuid()}/status", new { status = "RESOLVED" }, Etag(1)), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAsync(await PostAsync(c, $"{Root}/{Guid.NewGuid()}/status", new { status = "RESOLVED" }), HttpStatusCode.NotFound, "NOT_FOUND"); // 404 before 428
        await ProblemAsync(await PostAsync(c, $"{Root}/{Guid.NewGuid()}/priority", new { priority = "LOW" }), HttpStatusCode.NotFound, "NOT_FOUND");

        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = "   " }), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = new string('x', 4001) }), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = "a​b" }), HttpStatusCode.BadRequest, "VALIDATION_FAILED"); // format character
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = "x", extra = 1 }), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "NOPE" }, Etag(1)), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/priority", new { priority = "URGENT" }, Etag(1)), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        foreach (var bad in new[] { "W/\"AQAAAA==\"", "*", "AQAAAA==", "\"a\", \"b\"" })
        {
            await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "RESOLVED" }, bad), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        }

        var wrongType = new HttpRequestMessage(HttpMethod.Post, $"{Root}/{s.RequestId}/messages") { Content = new StringContent("{\"body\":\"x\"}", System.Text.Encoding.UTF8, "text/plain") };
        wrongType.Headers.TryAddWithoutValidation(PlatformConstants.XsrfHeaderName, c.Xsrf);
        await ProblemAsync(await c.Http.SendAsync(wrongType, Ct), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");

        var after = await RequestAsync(s.RequestId);
        Assert.Equal((1, "OPEN", "NORMAL"), after); // no refusal wrote anything
        Assert.Single(await EventsAsync(s.RequestId));
    }

    // ---------- If-Match ----------

    [Fact]
    public async Task A_missing_If_Match_is_428_after_the_404_check_and_a_stale_one_is_409_and_neither_changes_anything()
    {
        var c = await AgentAsync();
        var s = await SeedAsync();
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "RESOLVED" }), HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/priority", new { priority = "HIGH" }), HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "RESOLVED" }, Etag(7)), HttpStatusCode.Conflict, "STALE_VERSION");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "RESOLVED" }, "\"zz\""), HttpStatusCode.Conflict, "STALE_VERSION"); // not even decodable: never current
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/priority", new { priority = "HIGH" }, Etag(7)), HttpStatusCode.Conflict, "STALE_VERSION");
        Assert.Equal((1, "OPEN", "NORMAL"), await RequestAsync(s.RequestId));
        Assert.Single(await EventsAsync(s.RequestId));

        // a reply changes the ETag, so a tag read before it is stale
        var read = await c.Http.GetAsync($"{Root}/{s.RequestId}", Ct);
        var tag = read.Headers.ETag!.ToString();
        Assert.Equal(Etag(1), tag);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = "Merhaba" })).StatusCode);
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "IN_PROGRESS" }, tag), HttpStatusCode.Conflict, "STALE_VERSION");
    }

    // ---------- state machine ----------

    private static readonly HashSet<(string, string)> ValidAdmin =
    [
        ("OPEN", "IN_PROGRESS"), ("OPEN", "WAITING_ON_CUSTOMER"), ("OPEN", "RESOLVED"),
        ("IN_PROGRESS", "WAITING_ON_CUSTOMER"), ("IN_PROGRESS", "RESOLVED"),
        ("WAITING_ON_CUSTOMER", "IN_PROGRESS"), ("WAITING_ON_CUSTOMER", "RESOLVED"),
        ("RESOLVED", "IN_PROGRESS"),
    ];

    [Fact]
    public void The_admin_transition_table_allows_exactly_the_eight_approved_pairs_out_of_25()
    {
        var all = SupportVocabulary.Statuses.SelectMany(a => SupportVocabulary.Statuses.Select(b => (a, b))).ToList();
        Assert.Equal(25, all.Count);
        foreach (var (from, to) in all)
        {
            Assert.Equal(ValidAdmin.Contains((from, to)), SupportStateMachine.TryAdminTransition(from, to));
        }
    }

    [Fact]
    public async Task Over_HTTP_every_valid_pair_writes_one_event_and_bumps_the_version_and_every_other_pair_is_409_and_writes_nothing()
    {
        var c = await AgentAsync();
        foreach (var (from, to) in SupportVocabulary.Statuses.SelectMany(a => SupportVocabulary.Statuses.Select(b => (a, b))))
        {
            var s = await SeedAsync(from);
            var response = await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = to }, Etag(1));
            var events = await EventsAsync(s.RequestId);
            if (ValidAdmin.Contains((from, to)))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(Etag(2), response.Headers.ETag!.ToString());
                Assert.Equal((2, to), ((await RequestAsync(s.RequestId)).Version, (await RequestAsync(s.RequestId)).Status));
                var e = Assert.Single(events, x => x.EventType == "STATUS_CHANGED");
                Assert.Equal((from, to, "PLATFORM"), (e.FromStatus, e.ToStatus, e.ActorRealm));
                Assert.NotNull(e.ActorPlatformUserId);
                Assert.Null(e.ActorUserId);
                Assert.Equal(2, events.Count);
            }
            else
            {
                await ProblemAsync(response, HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
                Assert.Equal((1, from), ((await RequestAsync(s.RequestId)).Version, (await RequestAsync(s.RequestId)).Status));
                Assert.Single(events);
            }
        }
    }

    // ---------- messages, priority, CLOSED ----------

    [Fact]
    public async Task A_vendor_message_bumps_the_version_keeps_the_status_and_is_stored_as_a_PLATFORM_row()
    {
        var c = await AgentAsync();
        var s = await SeedAsync("WAITING_ON_CUSTOMER");
        var response = await PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = "  Bakıyoruz\nTeşekkürler  " });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(Etag(2), response.Headers.ETag!.ToString());
        var json = await PClient.JsonAsync(response);
        Assert.Equal("WAITING_ON_CUSTOMER", json.GetProperty("status").GetString());
        Assert.Equal(2, json.GetProperty("messages").GetArrayLength());
        Assert.Equal((2, "WAITING_ON_CUSTOMER"), ((await RequestAsync(s.RequestId)).Version, (await RequestAsync(s.RequestId)).Status));
        await using var ctx = _fx.Db.CreateContext();
        var m = await ctx.SupportMessages.AsNoTracking().Where(x => x.RequestId == s.RequestId && x.AuthorRealm == "PLATFORM").SingleAsync(Ct);
        Assert.Equal("Bakıyoruz\nTeşekkürler", m.Body);
        Assert.NotNull(m.AuthorPlatformUserId);
        Assert.Null(m.AuthorUserId);
        Assert.Single(await EventsAsync(s.RequestId)); // a reply is not a lifecycle event
    }

    [Fact]
    public async Task Changing_the_priority_writes_PRIORITY_CHANGED_bumps_the_version_and_refuses_a_no_op()
    {
        var c = await AgentAsync();
        var s = await SeedAsync(priority: "NORMAL");
        var response = await PostAsync(c, $"{Root}/{s.RequestId}/priority", new { priority = "HIGH" }, Etag(1));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((2, "OPEN", "HIGH"), await RequestAsync(s.RequestId));
        var e = Assert.Single(await EventsAsync(s.RequestId), x => x.EventType == "PRIORITY_CHANGED");
        Assert.Equal(("PLATFORM", null, null, "NORMAL", "HIGH"), (e.ActorRealm, e.FromStatus, e.ToStatus, e.FromPriority, e.ToPriority));
        var ev = (await PClient.JsonAsync(response)).GetProperty("events").EnumerateArray().ToList();
        var pc = Assert.Single(ev, x => x.GetProperty("eventType").GetString() == "PRIORITY_CHANGED");
        Assert.Equal(("NORMAL", "HIGH"), (pc.GetProperty("fromPriority").GetString(), pc.GetProperty("toPriority").GetString()));
        Assert.All(ev.Where(x => x.GetProperty("eventType").GetString() != "PRIORITY_CHANGED"),
            x => Assert.All(new[] { "fromPriority", "toPriority" }, k => Assert.Equal(System.Text.Json.JsonValueKind.Null, x.GetProperty(k).ValueKind)));
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/priority", new { priority = "HIGH" }, Etag(2)), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
        Assert.Equal((2, "OPEN", "HIGH"), await RequestAsync(s.RequestId));
    }

    [Fact]
    public async Task A_CLOSED_request_accepts_no_message_no_status_and_no_priority_change_and_nothing_is_written()
    {
        var c = await AgentAsync();
        var s = await SeedAsync("CLOSED");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = "geç kaldık" }), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "IN_PROGRESS" }, Etag(1)), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
        await ProblemAsync(await PostAsync(c, $"{Root}/{s.RequestId}/priority", new { priority = "LOW" }, Etag(1)), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
        Assert.Equal((1, "CLOSED", "NORMAL"), await RequestAsync(s.RequestId));
        Assert.Single(await EventsAsync(s.RequestId));
        await using var ctx = _fx.Db.CreateContext();
        Assert.Equal(1, await ctx.SupportMessages.CountAsync(x => x.RequestId == s.RequestId, Ct));
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync($"{Root}/{s.RequestId}", Ct)).StatusCode); // still readable
        Assert.DoesNotContain(await EventsAsync(s.RequestId), e => e.EventType == "VIEWED"); // a finished record gets no view event
    }

    // ---------- VIEWED ----------

    [Fact]
    public async Task Reading_writes_one_VIEWED_event_per_request_and_agent_per_15_minutes_even_for_parallel_reads_and_never_returns_it()
    {
        var name = await _fx.NewAgentAsync();
        var c = await AgentAsync(name);
        var other = await AgentAsync();
        var s = await SeedAsync();

        var agentId = (await _fx.UserAsync(name)).Id;

        async Task<int> Viewed()
        {
            await using var ctx = _fx.Db.CreateContext();
            return await ctx.SupportEvents.CountAsync(e => e.RequestId == s.RequestId && e.EventType == "VIEWED", Ct);
        }

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => c.Http.GetAsync($"{Root}/{s.RequestId}", Ct)));
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, await Viewed()); // atomic dedupe: parallel reads never double-write
        var json = await PClient.JsonAsync(await c.Http.GetAsync($"{Root}/{s.RequestId}", Ct));
        Assert.DoesNotContain(json.GetProperty("events").EnumerateArray(), e => e.GetProperty("eventType").GetString() == "VIEWED");
        Assert.Equal(1, await Viewed());
        Assert.Equal(1, (await EventsAsync(s.RequestId)).Count(e => e.EventType == "VIEWED" && e.ActorRealm == "PLATFORM" && e.ActorPlatformUserId == agentId));

        Assert.Equal(HttpStatusCode.OK, (await other.Http.GetAsync($"{Root}/{s.RequestId}", Ct)).StatusCode);
        Assert.Equal(2, await Viewed()); // another agent has its own window

        _fx.Time.Advance(PlatformSupportStore.ViewDedupe - TimeSpan.FromSeconds(30));
        await c.Http.GetAsync($"{Root}/{s.RequestId}", Ct);
        Assert.Equal(2, await Viewed());
        _fx.Time.Advance(TimeSpan.FromMinutes(1));
        await c.Http.GetAsync($"{Root}/{s.RequestId}", Ct);
        Assert.Equal(3, await Viewed()); // window passed

        Assert.Equal((1, "OPEN"), ((await RequestAsync(s.RequestId)).Version, (await RequestAsync(s.RequestId)).Status)); // a view never changes the ETag
    }

    // ---------- races ----------

    private static SupportCaller Customer(Seed s) => new(s.RequesterId, "Ali Veli", ["Manager"], CanViewAll: false);

    /// <summary>The REAL company write path (EfSupportRequests, its transaction runner and locks), not a simulation.</summary>
    private async Task<SupportWriteResult> CompanyAsync(Seed s, Func<EfSupportRequests, Task<SupportWriteResult>> call)
    {
        await using var ctx = _fx.Db.CreateContext();
        return await call(new EfSupportRequests(ctx, new EfTransactionRunner(ctx), _fx.Time));
    }

    [Fact]
    public async Task A_vendor_transition_racing_the_real_customer_close_has_exactly_one_winner_and_the_other_gets_409()
    {
        var c = await AgentAsync();
        int adminWins = 0, customerWins = 0;
        for (var round = 0; round < 12; round++)
        {
            var s = await SeedAsync();
            var admin = PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "IN_PROGRESS" }, Etag(1));
            var customer = Task.Run(() => CompanyAsync(s, store => store.CloseAsync(Customer(s), s.RequestId, EntityTag.FromRowVersion(BitConverter.GetBytes(1)), Ct)));
            var response = await admin;
            var closed = await customer;
            Assert.Equal(1, (response.StatusCode == HttpStatusCode.OK ? 1 : 0) + (closed.Succeeded ? 1 : 0)); // exactly one wins
            var final = await RequestAsync(s.RequestId);
            var events = await EventsAsync(s.RequestId);
            Assert.Equal(2, final.Version);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                adminWins++;
                Assert.Equal(SupportFailure.Stale, closed.Failure);
                Assert.Equal("IN_PROGRESS", final.Status);
                Assert.Single(events, e => e.EventType == "STATUS_CHANGED" && e.ActorRealm == "PLATFORM");
                Assert.DoesNotContain(events, e => e.EventType == "CLOSED");
            }
            else
            {
                customerWins++;
                await ProblemAsync(response, HttpStatusCode.Conflict, "STALE_VERSION");
                Assert.Equal("CLOSED", final.Status);
                var closedEvent = Assert.Single(events, e => e.EventType == "CLOSED");
                Assert.Equal(("OPEN", "CLOSED", "COMPANY"), (closedEvent.FromStatus, closedEvent.ToStatus, closedEvent.ActorRealm));
                Assert.DoesNotContain(events, e => e.EventType == "STATUS_CHANGED");
            }
        }

        Assert.Equal(12, adminWins + customerWins);
    }

    [Fact]
    public async Task A_vendor_transition_racing_a_real_customer_reply_never_loses_the_reply_and_never_applies_a_stale_transition()
    {
        var c = await AgentAsync();
        for (var round = 0; round < 10; round++)
        {
            var s = await SeedAsync("WAITING_ON_CUSTOMER");
            var admin = PostAsync(c, $"{Root}/{s.RequestId}/status", new { status = "RESOLVED" }, Etag(1));
            var reply = Task.Run(() => CompanyAsync(s, store => store.AddMessageAsync(Customer(s), s.RequestId, "cevap", null, Ct)));
            var response = await admin;
            Assert.True((await reply).Succeeded); // a reply needs no If-Match: it is never refused here
            var final = await RequestAsync(s.RequestId);
            var events = await EventsAsync(s.RequestId);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                Assert.Equal((3, "OPEN"), (final.Version, final.Status)); // RESOLVED first, then the reply reopened it
                Assert.Equal(2, events.Count(e => e.EventType == "STATUS_CHANGED"));
            }
            else
            {
                await ProblemAsync(response, HttpStatusCode.Conflict, "STALE_VERSION");
                Assert.Equal((2, "IN_PROGRESS"), (final.Version, final.Status)); // the reply came first and moved WAITING_ON_CUSTOMER to IN_PROGRESS
                Assert.Single(events, e => e.EventType == "STATUS_CHANGED" && e.ActorRealm == "COMPANY");
            }
        }
    }

    [Fact]
    public async Task Parallel_reads_during_real_customer_closes_and_replies_never_fail_or_deadlock_and_a_skipped_view_is_harmless()
    {
        var c = await AgentAsync();
        for (var round = 0; round < 8; round++)
        {
            var s = await SeedAsync();
            _fx.Time.Advance(PlatformSupportStore.ViewDedupe + TimeSpan.FromMinutes(1)); // every round opens a fresh dedupe window
            var reads = Enumerable.Range(0, 6).Select(_ => c.Http.GetAsync($"{Root}/{s.RequestId}", Ct)).ToList();
            var reply = Task.Run(() => CompanyAsync(s, store => store.AddMessageAsync(Customer(s), s.RequestId, "merhaba", null, Ct)));
            var close = Task.Run(() => CompanyAsync(s, store => store.CloseAsync(Customer(s), s.RequestId, EntityTag.FromRowVersion(BitConverter.GetBytes(2)), Ct)));
            var responses = await Task.WhenAll(reads);
            Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode)); // a GET never fails: a 1205 on the VIEWED insert is swallowed
            Assert.True((await reply).Succeeded || (await reply).Failure is SupportFailure.Busy or SupportFailure.NotFound);
            await close;
            Assert.True((await EventsAsync(s.RequestId)).Count(e => e.EventType == "VIEWED") <= 1);
        }
    }

    [Fact]
    public async Task Two_agents_changing_the_status_with_the_same_ETag_have_exactly_one_winner()
    {
        var a = await AgentAsync();
        var b = await AgentAsync();
        for (var round = 0; round < 8; round++)
        {
            var s = await SeedAsync();
            var results = await Task.WhenAll(
                PostAsync(a, $"{Root}/{s.RequestId}/status", new { status = "IN_PROGRESS" }, Etag(1)),
                PostAsync(b, $"{Root}/{s.RequestId}/status", new { status = "RESOLVED" }, Etag(1)));
            Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
            await ProblemAsync(Assert.Single(results, r => r.StatusCode != HttpStatusCode.OK), HttpStatusCode.Conflict, "STALE_VERSION");
            Assert.Equal(2, (await RequestAsync(s.RequestId)).Version);
            Assert.Single(await EventsAsync(s.RequestId), e => e.EventType == "STATUS_CHANGED");
        }
    }

    [Fact]
    public async Task Parallel_vendor_messages_each_bump_the_version_once()
    {
        var c = await AgentAsync();
        var s = await SeedAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => PostAsync(c, $"{Root}/{s.RequestId}/messages", new { body = "m" + i })));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(7, (await RequestAsync(s.RequestId)).Version);
        await using var ctx = _fx.Db.CreateContext();
        Assert.Equal(7, await ctx.SupportMessages.CountAsync(x => x.RequestId == s.RequestId, Ct));
    }

    // ---------- list ----------

    [Fact]
    public async Task The_keyset_list_pages_without_gaps_or_duplicates_filters_by_status_and_rejects_bad_cursors_and_parameters()
    {
        var c = await AgentAsync();
        var baseTime = DateTimeOffset.UtcNow.AddDays(-30);
        var same = baseTime.AddMinutes(5); // two rows share an UpdatedAt: the id breaks the tie
        var seeded = new List<Guid>();
        foreach (var at in new[] { baseTime, same, same, baseTime.AddMinutes(9), baseTime.AddMinutes(1) })
        {
            seeded.Add((await SeedAsync("RESOLVED", updatedAt: at)).RequestId);
        }

        var seen = new List<(Guid Id, DateTime At)>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var url = Root + "?status=RESOLVED&pageSize=2" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var json = await PClient.JsonAsync(await c.Http.GetAsync(url, Ct));
            Assert.True(json.GetProperty("items").GetArrayLength() <= 2);
            foreach (var i in json.GetProperty("items").EnumerateArray())
            {
                Assert.Equal("RESOLVED", i.GetProperty("status").GetString());
                seen.Add((i.GetProperty("supportRequestId").GetGuid(), i.GetProperty("updatedAt").GetDateTime()));
            }

            cursor = json.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null : json.GetProperty("nextCursor").GetString();
            pages++;
        }
        while (cursor is not null && pages < 200);

        Assert.Equal(seen.Count, seen.Select(x => x.Id).Distinct().Count());
        Assert.All(seeded, id => Assert.Contains(seen, x => x.Id == id));
        Assert.Equal(seen.OrderByDescending(x => x.At).Select(x => x.At), seen.Select(x => x.At)); // newest activity first

        await ProblemAsync(await c.Http.GetAsync(Root + "?cursor=garbage", Ct), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await ProblemAsync(await c.Http.GetAsync(Root + "?cursor=" + Uri.EscapeDataString(new string('A', 600)), Ct), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await ProblemAsync(await c.Http.GetAsync(Root + "?status=NOPE", Ct), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await ProblemAsync(await c.Http.GetAsync(Root + "?pageSize=0", Ct), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await ProblemAsync(await c.Http.GetAsync(Root + "?pageSize=101", Ct), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        await ProblemAsync(await c.Http.GetAsync(Root + "?scope=all", Ct), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync(Root + "?pageSize=100", Ct)).StatusCode);
    }

    // ---------- CLI effects on sessions ----------

    [Fact]
    public async Task Disabling_or_resetting_an_agent_ends_its_session_at_once_and_a_reset_forces_a_password_change()
    {
        var disabled = await _fx.NewAgentAsync();
        var c1 = await AgentAsync(disabled);
        Assert.Equal(HttpStatusCode.OK, (await c1.MeAsync()).StatusCode);
        await using (var db = _fx.NewContext())
        {
            Assert.Equal(PlatformUserChange.Done, await PlatformAdminProvisioner.DisableAsync(db, disabled, _fx.Time.GetUtcNow(), Ct));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await c1.MeAsync()).StatusCode);
        var again = _factory.NewClient();
        await again.CsrfAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await again.LoginAsync(disabled, PlatformDbFixture.Strong)).StatusCode);

        var reset = await _fx.NewAgentAsync();
        var c2 = await AgentAsync(reset);
        await using (var db = _fx.NewContext())
        {
            Assert.Equal(PlatformUserChange.Done, await PlatformAdminProvisioner.ResetPasswordAsync(db, reset, "Another-Strong-Pw-9!", _fx.Time.GetUtcNow(), 100_000, Ct));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await c2.MeAsync()).StatusCode);
        var c3 = _factory.NewClient();
        await c3.CsrfAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c3.LoginAsync(reset, PlatformDbFixture.Strong)).StatusCode); // the old password is gone
        Assert.Equal(HttpStatusCode.OK, (await c3.LoginAsync(reset, "Another-Strong-Pw-9!")).StatusCode);
        await ProblemAsync(await c3.Http.GetAsync(Root, Ct), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
        var same = await c3.SendAsync(HttpMethod.Post, PClient.Base + "/password", new { currentPassword = "Another-Strong-Pw-9!", newPassword = "Another-Strong-Pw-9!" });
        Assert.Equal(HttpStatusCode.BadRequest, same.StatusCode);
        Assert.Contains("SameAsCurrent", await same.Content.ReadAsStringAsync(Ct));
    }
}
