using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using YapiMarket.Application.Audit;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.UserTestKit;

namespace YapiMarket.IntegrationTests;

/// <summary>ADR-055 S2: the user API, changeOwnPassword, the MustChangePassword gate and the session stamp. Own fixture = own throwaway database.</summary>
[Trait("Category", "LocalDb")]
public class UserManagementApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private readonly UserTestKit _k = new(fx);

    // ---------- authorization ----------

    [Theory]
    [InlineData(AuthRoles.Purchasing)]
    [InlineData(AuthRoles.Warehouse)]
    [InlineData(AuthRoles.Shelf)]
    [InlineData(AuthRoles.Sales)]
    public async Task Every_non_manager_role_is_forbidden_on_every_user_operation_by_cookie_and_bearer(string role)
    {
        var target = Guid.NewGuid();
        var path = $"{Users}/{target:D}";
        const string tag = "\"AAAAAAAAB9E=\"";
        var calls = new (HttpMethod Method, string Path, object? Body, string? IfMatch)[]
        {
            (HttpMethod.Get, Users, null, null),
            (HttpMethod.Post, Users, new { userName = "x.y", displayName = "X", roles = new[] { "Sales" }, initialPassword = "Long-enough-pw-1" }, null),
            (HttpMethod.Get, path, null, null),
            (HttpMethod.Put, path, new { displayName = "X" }, tag),
            (HttpMethod.Put, path + "/roles", new { roles = new[] { "Sales" } }, tag),
            (HttpMethod.Post, path + "/deactivate", null, tag),
            (HttpMethod.Post, path + "/reactivate", null, tag),
            (HttpMethod.Post, path + "/reset-password", new { newPassword = "Long-enough-pw-1" }, null),
            (HttpMethod.Post, path + "/revoke-sessions", null, null),
        };

        foreach (var actor in new[] { await _k.BearerAsync(role), await _k.CookieAsync(role) })
        {
            foreach (var (method, p, body, ifMatch) in calls)
            {
                var response = await SendAsync(actor, method, p, body, ifMatch);
                await ProblemAssert.ProblemAsync(response, HttpStatusCode.Forbidden, "FORBIDDEN");
            }
        }

        await using var db = fx.Db.CreateContext();
        Assert.False(await db.Users.AnyAsync(u => u.UserName == "x.y", Ct)); // the refused createUser wrote nothing
    }

    [Fact]
    public async Task Unauthenticated_calls_are_401_and_a_cookie_write_without_antiforgery_is_csrf_403_before_anything_else()
    {
        var anonymous = fx.Anonymous();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Users, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(Password, new StringContent("{}", Encoding.UTF8, "application/json"), Ct)).StatusCode);

        var manager = await _k.CookieAsync(AuthRoles.Manager);
        var response = await manager.Client.SendAsync(Req(HttpMethod.Post, Users, new { userName = "csrf.x" }), Ct); // no X-XSRF-TOKEN
        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
    }

    // ---------- createUser / getUser ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateUser_returns_201_with_location_etag_the_flag_and_exactly_one_audit_row_without_the_password(bool cookie)
    {
        var manager = cookie ? await _k.CookieAsync(AuthRoles.Manager) : await _k.BearerAsync(AuthRoles.Manager);
        var password = NewPassword();
        var name = "Mixed." + Guid.NewGuid().ToString("N")[..8];

        var response = await SendAsync(manager, HttpMethod.Post, Users, new { userName = name, displayName = "  Ayşe Kaya  ", roles = new[] { "Shelf", "Warehouse" }, initialPassword = password });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(password, text, StringComparison.Ordinal);
        var body = JsonDocument.Parse(text).RootElement;
        var id = body.GetProperty("userId").GetGuid();
        Assert.Equal($"/api/v1/users/{id:D}", response.Headers.Location?.ToString());
        Assert.Equal(body.GetProperty("etag").GetString(), response.Headers.ETag!.Tag);
        Assert.Equal(name.ToLowerInvariant(), body.GetProperty("userName").GetString());
        Assert.Equal("Ayşe Kaya", body.GetProperty("displayName").GetString());
        Assert.Equal(["Warehouse", "Shelf"], body.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ToArray()); // ADR-026 order
        Assert.True(body.GetProperty("isActive").GetBoolean());
        Assert.True(body.GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("deactivatedAt").ValueKind);
        Assert.DoesNotContain(body.EnumerateObject(), p => p.Name.Contains("assword", StringComparison.Ordinal) && p.Name != "mustChangePassword");

        var audit = Assert.Single(await _k.AuditAsync(id));
        Assert.Equal(("UserCreated", manager.User.Id), (audit.EventType, audit.Actor));
        Assert.DoesNotContain(password, audit.Changes, StringComparison.Ordinal);
        using (var changes = JsonDocument.Parse(audit.Changes))
        {
            Assert.Equal(["userName", "displayName", "roles"], changes.RootElement.EnumerateArray().Select(c => c.GetProperty("field").GetString()).ToArray());
        }

        var again = await SendAsync(manager, HttpMethod.Post, Users, new { userName = name.ToUpperInvariant(), displayName = "Other", roles = new[] { "Sales" }, initialPassword = NewPassword() });
        await ProblemAssert.ProblemAsync(again, HttpStatusCode.Conflict, "DUPLICATE_VALUE");
        Assert.Single(await _k.AuditAsync(id)); // the refused retry added nothing

        var get = await SendAsync(manager, HttpMethod.Get, $"{Users}/{id:D}");
        Assert.Equal(response.Headers.ETag.Tag, get.Headers.ETag!.Tag);

        var session = await fx.SignInMobileAsync(new TestUser(id, name.ToLowerInvariant(), password, ["Warehouse", "Shelf"])); // the Manager's initial password works
        var me = await BodyAsync(await AuthHttp.BearerClient(fx.Factory, session.AccessToken).GetAsync(AuthHttp.Me, Ct));
        Assert.True(me.GetProperty("mustChangePassword").GetBoolean());
    }

    [Fact]
    public async Task CreateUser_validation_media_type_size_and_password_policy()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var ok = new Dictionary<string, object> { ["userName"] = NewName("v"), ["displayName"] = "Valid Name", ["roles"] = new[] { "Sales" }, ["initialPassword"] = NewPassword() };

        async Task<HttpResponseMessage> Post(Action<Dictionary<string, object>> tweak)
        {
            var body = new Dictionary<string, object>(ok);
            body["userName"] = NewName("v");
            tweak(body);
            return await SendAsync(manager, HttpMethod.Post, Users, body);
        }

        await ProblemAssert.ValidationAsync(await Post(b => b.Remove("displayName")), "displayName");
        await ProblemAssert.ValidationAsync(await Post(b => b["extra"] = 1), "extra");
        await ProblemAssert.ValidationAsync(await Post(b => b["userName"] = "bad name"), "userName");
        await ProblemAssert.ValidationAsync(await Post(b => b["displayName"] = "evil‮name"), "displayName");
        await ProblemAssert.ValidationAsync(await Post(b => b["roles"] = Array.Empty<string>()), "roles");
        await ProblemAssert.ValidationAsync(await Post(b => b["roles"] = new[] { "Boss" }), "roles");
        await ProblemAssert.ValidationAsync(await Post(b => b["roles"] = new[] { "Sales", "Sales" }), "roles");
        await ProblemAssert.ValidationAsync(await Post(b => b["roles"] = "Sales"), "roles");

        // the password policy answers PASSWORD_REJECTED with the violated rules, never the password
        var weak = "Ab1" + Guid.NewGuid().ToString("N")[..3];
        var rejected = await ProblemAssert.ProblemAsync(await Post(b => b["initialPassword"] = weak), HttpStatusCode.BadRequest, "PASSWORD_REJECTED");
        Assert.Equal(["TooShort"], rejected.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ToArray());
        var named = NewName("pw");
        var contains = await ProblemAssert.ProblemAsync(await Post(b => { b["userName"] = named; b["initialPassword"] = "x" + named + "xxxxxx"; }), HttpStatusCode.BadRequest, "PASSWORD_REJECTED");
        Assert.Contains("ContainsUserName", contains.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
        var common = await ProblemAssert.ProblemAsync(await Post(b => b["initialPassword"] = "password1234"), HttpStatusCode.BadRequest, "PASSWORD_REJECTED");
        Assert.Contains("TooCommon", common.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
        var tooLong = await ProblemAssert.ProblemAsync(await Post(b => b["initialPassword"] = new string('a', 129) + "Q1"), HttpStatusCode.BadRequest, "PASSWORD_REJECTED");
        Assert.Contains("TooLong", tooLong.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
        Assert.DoesNotContain(weak, await ReadAsync(await Post(b => b["initialPassword"] = weak)), StringComparison.Ordinal); // the answer never echoes the password

        // JSON only (415) and at most 4096 bytes (400)
        var text = new HttpRequestMessage(HttpMethod.Post, Users) { Content = new StringContent("{}", Encoding.UTF8, "text/plain") };
        await ProblemAssert.ProblemAsync(await manager.Client.SendAsync(text, Ct), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");
        var big = JsonSerializer.Serialize(new { userName = NewName("big"), displayName = "x", roles = new[] { "Sales" }, initialPassword = new string('p', 4200) });
        await ProblemAssert.ProblemAsync(await manager.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post, Users) { Content = new StringContent(big, Encoding.UTF8, "application/json") }, Ct), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
    }

    private static async Task<string> ReadAsync(HttpResponseMessage response) => await response.Content.ReadAsStringAsync(Ct);

    [Fact]
    public async Task GetUser_validates_the_id_and_answers_404_for_an_unknown_user()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Get, $"{Users}/not-a-guid"), "userId");
        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Get, $"{Users}/{Guid.NewGuid():D}"), HttpStatusCode.NotFound, "NOT_FOUND");
    }

    // ---------- listUsers ----------

    [Fact]
    public async Task ListUsers_filters_sorts_pages_and_rejects_bad_parameters()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var prefix = "lst" + Guid.NewGuid().ToString("N")[..6];
        var a = await _k.CreateViaApiAsync(manager, ["Sales"], prefix + ".a");
        var b = await _k.CreateViaApiAsync(manager, ["Warehouse"], prefix + ".b");
        var c = await _k.CreateViaApiAsync(manager, ["Sales", "Shelf"], prefix + ".c");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(manager, HttpMethod.Post, $"{Users}/{b.Id:D}/deactivate", ifMatch: b.ETag)).StatusCode);

        async Task<JsonElement> List(string query) => await BodyAsync(await SendAsync(manager, HttpMethod.Get, Users + query));
        static string[] Names(JsonElement page) => page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("userName").GetString()!).ToArray();

        var all = await List($"?q={prefix}");
        Assert.Equal([prefix + ".a", prefix + ".b", prefix + ".c"], Names(all)); // default userName ascending
        Assert.Equal(3, all.GetProperty("totalCount").GetInt32());
        Assert.Equal([prefix + ".c", prefix + ".b", prefix + ".a"], Names(await List($"?q={prefix}&sort=-userName")));
        Assert.Equal([prefix + ".a", prefix + ".c"], Names(await List($"?q={prefix}&isActive=true")));
        Assert.Equal([prefix + ".b"], Names(await List($"?q={prefix}&isActive=false")));
        Assert.Equal([prefix + ".a", prefix + ".c"], Names(await List($"?q={prefix}&role=Sales")));
        Assert.Equal([prefix + ".c"], Names(await List($"?q={prefix}&role=Shelf")));
        var page2 = await List($"?q={prefix}&pageSize=2&page=2");
        Assert.Equal([prefix + ".c"], Names(page2));
        Assert.Equal((2, 2, 3), (page2.GetProperty("page").GetInt32(), page2.GetProperty("pageSize").GetInt32(), page2.GetProperty("totalCount").GetInt32()));
        Assert.Equal(c.ETag, all.GetProperty("items")[2].GetProperty("etag").GetString());
        Assert.Equal([prefix + ".a", prefix + ".b", prefix + ".c"], Names(await List($"?q={prefix.ToUpperInvariant()}&sort=createdAt")).Order().ToArray());
        Assert.Empty(Names(await List("?q=%25no-such-user-%25")));
        _ = a;

        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Get, Users + "?page=0"), "page");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Get, Users + "?pageSize=101"), "pageSize");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Get, Users + "?sort=password"), "sort");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Get, Users + "?role=Boss"), "role");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Get, Users + "?isActive=maybe"), "isActive");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Get, Users + "?q="), "q");
    }

    // ---------- updateUser / If-Match ----------

    [Fact]
    public async Task UpdateUser_needs_a_current_if_match_writes_one_audit_row_and_a_same_value_is_a_no_op()
    {
        var manager = await _k.CookieAsync(AuthRoles.Manager);
        var user = await _k.CreateViaApiAsync(manager, ["Sales"]);
        var path = $"{Users}/{user.Id:D}";

        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Put, path, new { displayName = "New Name" }), HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Put, path, new { displayName = "New Name" }, "W/\"abc\""), "If-Match");
        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Put, path, new { displayName = "New Name" }, "\"AAAAAAAAB9E=\""), HttpStatusCode.Conflict, "STALE_VERSION");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Put, path, new { displayName = "" }, user.ETag), "displayName");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Put, path, new { displayName = "x", userName = "renamed" }, user.ETag), "userName");
        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Put, $"{Users}/{Guid.NewGuid():D}", new { displayName = "x" }), HttpStatusCode.NotFound, "NOT_FOUND"); // 404 before 428
        var text = new HttpRequestMessage(HttpMethod.Put, path) { Content = new StringContent("{}", Encoding.UTF8, "text/plain") };
        text.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", manager.Xsrf);
        await ProblemAssert.ProblemAsync(await manager.Client.SendAsync(text, Ct), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");
        Assert.Single(await _k.AuditAsync(user.Id)); // only UserCreated so far

        var ok = await SendAsync(manager, HttpMethod.Put, path, new { displayName = "New Name" }, user.ETag);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var newTag = ok.Headers.ETag!.Tag;
        Assert.NotEqual(user.ETag, newTag);
        Assert.Equal("New Name", (await BodyAsync(ok)).GetProperty("displayName").GetString());
        var rows = await _k.AuditAsync(user.Id);
        Assert.Equal(["UserCreated", "UserDisplayNameChanged"], rows.Select(r => r.EventType).ToArray());
        Assert.Contains("\"old\":\"Test ", rows[1].Changes, StringComparison.Ordinal);
        Assert.Contains("\"new\":\"New Name\"", rows[1].Changes, StringComparison.Ordinal);

        // the old tag is stale now; the same value is a no-op without a new tag or audit row
        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Put, path, new { displayName = "Other" }, user.ETag), HttpStatusCode.Conflict, "STALE_VERSION");
        var noop = await SendAsync(manager, HttpMethod.Put, path, new { displayName = "  New Name " }, newTag);
        Assert.Equal(HttpStatusCode.OK, noop.StatusCode);
        Assert.Equal(newTag, noop.Headers.ETag!.Tag);
        Assert.Equal(2, (await _k.AuditAsync(user.Id)).Count);
    }

    // ---------- replaceUserRoles ----------

    [Fact]
    public async Task ReplaceUserRoles_bumps_the_etag_audits_old_and_new_and_applies_live_without_revoking_sessions()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var user = await _k.CreateViaApiAsync(manager, ["Sales"]);
        var session = await fx.SignInMobileAsync(user.User);
        var userClient = AuthHttp.BearerClient(fx.Factory, session.AccessToken);
        var path = $"{Users}/{user.Id:D}/roles";
        user = user with { ETag = await ETagAsync(manager, user.Id) }; // the sign-in touched the row, so the creation tag is stale

        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Put, path, new { roles = new[] { "Shelf" } }), HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Put, path, new { roles = new[] { "Shelf" } }, "\"AAAAAAAAB9E=\""), HttpStatusCode.Conflict, "STALE_VERSION");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Put, path, new { roles = new[] { "Boss" } }, user.ETag), "roles");
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Put, path, new { roles = Array.Empty<string>() }, user.ETag), "roles");

        var ok = await SendAsync(manager, HttpMethod.Put, path, new { roles = new[] { "Shelf", "Warehouse" } }, user.ETag);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.NotEqual(user.ETag, ok.Headers.ETag!.Tag);
        Assert.Equal(["Warehouse", "Shelf"], (await BodyAsync(ok)).GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ToArray());
        Assert.Equal(["Shelf", "Warehouse"], await _k.RolesOfAsync(user.Id));

        var rows = await _k.AuditAsync(user.Id);
        Assert.Equal(["UserCreated", "UserRolesChanged"], rows.Select(r => r.EventType).ToArray());
        Assert.Contains("\"old\":\"Sales\"", rows[1].Changes, StringComparison.Ordinal);
        Assert.Contains("\"new\":\"Warehouse,Shelf\"", rows[1].Changes, StringComparison.Ordinal);

        // live: the existing token sees the new roles on the next request, the session is untouched
        var me = await BodyAsync(await userClient.GetAsync(AuthHttp.Me, Ct));
        Assert.Equal(["Warehouse", "Shelf"], me.GetProperty("roles").EnumerateArray().Select(r => r.GetString()).ToArray());
        Assert.Null((await AuthHttp.SessionAsync(fx, session.SessionId)).RevokedAt);

        var same = await SendAsync(manager, HttpMethod.Put, path, new { roles = new[] { "Warehouse", "Shelf" } }, ok.Headers.ETag.Tag);
        Assert.Equal(HttpStatusCode.OK, same.StatusCode);
        Assert.Equal(2, (await _k.AuditAsync(user.Id)).Count); // same set: no write, no audit row
    }

    // ---------- deactivate / reactivate ----------

    [Fact]
    public async Task DeactivateUser_kills_cookie_jwt_and_refresh_at_once_blocks_login_and_reactivation_restores_it()
    {
        var manager = await _k.CookieAsync(AuthRoles.Manager);
        var user = await fx.CreateUserAsync([AuthRoles.Warehouse]);
        var web = await fx.SignInWebAsync(user);
        var mobile = await fx.SignInMobileAsync(user);
        var mobileClient = AuthHttp.BearerClient(fx.Factory, mobile.AccessToken);
        var before = await _k.UserRowAsync(user.Id);
        var path = $"{Users}/{user.Id:D}";
        var tag = await ETagAsync(manager, user.Id);

        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Post, path + "/deactivate"), HttpStatusCode.PreconditionRequired, "PRECONDITION_REQUIRED");
        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Post, path + "/deactivate", ifMatch: "\"AAAAAAAAB9E=\""), HttpStatusCode.Conflict, "STALE_VERSION");
        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Post, $"{Users}/{Guid.NewGuid():D}/deactivate", ifMatch: tag), HttpStatusCode.NotFound, "NOT_FOUND");
        Assert.Equal(HttpStatusCode.OK, (await web.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);

        var response = await SendAsync(manager, HttpMethod.Post, path + "/deactivate", ifMatch: tag);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.False(body.GetProperty("isActive").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, body.GetProperty("deactivatedAt").ValueKind);

        // cookie, JWT and refresh token are dead at once; both logins say ACCOUNT_DISABLED
        Assert.Equal(HttpStatusCode.Unauthorized, (await web.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await mobileClient.GetAsync(AuthHttp.Me, Ct)).StatusCode);
        var refresh = await fx.Anonymous().PostJsonAsync(AuthHttp.Refresh, new { refreshToken = mobile.RefreshToken });
        await ProblemAssert.ProblemAsync(refresh, HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
        var xsrf = await ApiFixture.FetchXsrfAsync(fx.Anonymous());
        var disabledMobile = await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password });
        await ProblemAssert.ProblemAsync(disabledMobile, HttpStatusCode.Unauthorized, "ACCOUNT_DISABLED");
        var webAnon = ApiFixture.NewClient(fx.Factory);
        var disabledWeb = await webAnon.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = user.Password }, await ApiFixture.FetchXsrfAsync(webAnon));
        await ProblemAssert.ProblemAsync(disabledWeb, HttpStatusCode.Unauthorized, "ACCOUNT_DISABLED");
        _ = xsrf;

        var after = await _k.UserRowAsync(user.Id);
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        Assert.False(after.IsActive);
        Assert.All(await AuthHttp.SessionsOfAsync(fx, user.Id), s => Assert.Equal(YapiMarket.Infrastructure.Identity.SessionRevocationReason.UserDeactivated, s.RevokedReason));

        // a repeat is an invalid transition; the stale tag is checked first
        var inactiveTag = await ETagAsync(manager, user.Id); // the refused logins above touched the row, so the tag moved
        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Post, path + "/deactivate", ifMatch: inactiveTag), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");
        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Post, path + "/reactivate", ifMatch: tag), HttpStatusCode.Conflict, "STALE_VERSION");

        var reactivated = await SendAsync(manager, HttpMethod.Post, path + "/reactivate", ifMatch: inactiveTag);
        Assert.Equal(HttpStatusCode.OK, reactivated.StatusCode);
        Assert.True((await BodyAsync(reactivated)).GetProperty("isActive").GetBoolean());
        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Post, path + "/reactivate", ifMatch: reactivated.Headers.ETag!.Tag), HttpStatusCode.Conflict, "INVALID_STATE_TRANSITION");

        Assert.Equal(HttpStatusCode.Unauthorized, (await mobileClient.GetAsync(AuthHttp.Me, Ct)).StatusCode); // the old sessions stay dead
        var relogin = await fx.SignInMobileAsync(user); // a fresh login works again
        Assert.Equal(HttpStatusCode.OK, (await AuthHttp.BearerClient(fx.Factory, relogin.AccessToken).GetAsync(AuthHttp.Me, Ct)).StatusCode);

        Assert.Equal(["UserDeactivated", "UserReactivated"], (await _k.AuditAsync(user.Id)).Select(r => r.EventType).ToArray());
    }

    // ---------- self lockout / last manager ----------

    [Fact]
    public async Task Self_deactivation_and_removing_the_own_Manager_role_are_SELF_LOCKOUT_even_for_the_last_manager()
    {
        var a = await _k.BearerAsync(AuthRoles.Manager);
        var other = await _k.BearerAsync(AuthRoles.Manager);
        var path = $"{Users}/{a.User.Id:D}";
        var tag = await ETagAsync(a, a.User.Id);

        // two managers: self-lockout, not last-manager
        await ProblemAssert.ProblemAsync(await SendAsync(a, HttpMethod.Post, path + "/deactivate", ifMatch: tag), HttpStatusCode.Conflict, "SELF_LOCKOUT");
        await ProblemAssert.ProblemAsync(await SendAsync(a, HttpMethod.Put, path + "/roles", new { roles = new[] { "Shelf" } }, tag), HttpStatusCode.Conflict, "SELF_LOCKOUT");
        // keeping the Manager role (and adding one) is fine
        var keep = await SendAsync(a, HttpMethod.Put, path + "/roles", new { roles = new[] { "Manager", "Shelf" } }, tag);
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);

        // the only active Manager: the same answer (SELF_LOCKOUT is decided before LAST_MANAGER)
        await _k.IsolateManagersAsync(a.User.Id);
        Assert.Equal(1, await _k.ActiveManagerCountAsync());
        var tag2 = await ETagAsync(a, a.User.Id);
        await ProblemAssert.ProblemAsync(await SendAsync(a, HttpMethod.Post, path + "/deactivate", ifMatch: tag2), HttpStatusCode.Conflict, "SELF_LOCKOUT");
        await ProblemAssert.ProblemAsync(await SendAsync(a, HttpMethod.Put, path + "/roles", new { roles = new[] { "Sales" } }, tag2), HttpStatusCode.Conflict, "SELF_LOCKOUT");

        Assert.Equal(["UserRolesChanged"], (await _k.AuditAsync(a.User.Id)).Select(r => r.EventType).ToArray()); // refusals wrote nothing
        Assert.Equal(["Manager", "Shelf"], await _k.RolesOfAsync(a.User.Id));
        Assert.Equal(HttpStatusCode.OK, (await a.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);
        _ = other;
    }

    [Fact]
    public async Task The_last_active_Manager_cannot_be_deactivated_or_lose_the_role_by_someone_else_but_inactive_managers_do_not_count()
    {
        var m1 = await fx.CreateUserAsync([AuthRoles.Manager]);
        var m2 = await fx.CreateUserAsync([AuthRoles.Manager]);
        await _k.IsolateManagersAsync(m1.Id, m2.Id);
        await AuthHttp.SetActiveAsync(fx, m2.Id, false);
        Assert.Equal(1, await _k.ActiveManagerCountAsync());

        // an actor that is not the target (here a stale or inactive manager session) meets LAST_MANAGER; the HTTP path cannot reach it
        // with a healthy session, so the port is called directly
        await using var scope = fx.Factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserAdministration>();
        var detail = (await users.GetAsync(m1.Id, Ct))!;

        var deactivate = await users.DeactivateAsync(m1.Id, detail.ETag, m2.Id, Ct);
        Assert.Equal(UserFailure.LastManager, deactivate.Failure);
        var remove = await users.ReplaceRolesAsync(m1.Id, detail.ETag, [AuthRoles.Sales], m2.Id, Ct);
        Assert.Equal(UserFailure.LastManager, remove.Failure);
        Assert.Equal(["Manager"], await _k.RolesOfAsync(m1.Id));
        Assert.True((await _k.UserRowAsync(m1.Id)).IsActive);
        Assert.Empty(await _k.AuditAsync(m1.Id));

        // an inactive Manager does not count and may lose the role
        var inactive = (await users.GetAsync(m2.Id, Ct))!;
        var ok = await users.ReplaceRolesAsync(m2.Id, inactive.ETag, [AuthRoles.Sales], m1.Id, Ct);
        Assert.True(ok.Succeeded);
        Assert.Equal(1, await _k.ActiveManagerCountAsync());
    }

    // ---------- resetUserPassword ----------

    [Fact]
    public async Task ResetUserPassword_replaces_the_password_clears_the_lockout_sets_the_flag_and_ends_every_session()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var user = await fx.CreateUserAsync([AuthRoles.Sales]);
        var web = await fx.SignInWebAsync(user);
        var mobile = await fx.SignInMobileAsync(user);
        var path = $"{Users}/{user.Id:D}/reset-password";
        const string newPassword = "Reset-Pw-2026-qx";

        for (var i = 0; i < 5; i++) // lock the account
        {
            await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = "wrong-" + i });
        }

        Assert.NotNull((await _k.UserRowAsync(user.Id)).LockoutEnd);
        await ProblemAssert.ProblemAsync(await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password }), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");

        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Post, $"{Users}/{Guid.NewGuid():D}/reset-password", new { newPassword = "x" }), HttpStatusCode.NotFound, "NOT_FOUND"); // 404 before policy
        var rejected = await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Post, path, new { newPassword = "short" }), HttpStatusCode.BadRequest, "PASSWORD_REJECTED");
        Assert.Equal(["TooShort"], rejected.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ToArray());
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Post, path, new { newPassword = "x", other = 1 }), "other");

        var response = await SendAsync(manager, HttpMethod.Post, path, new { newPassword });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(newPassword, text, StringComparison.Ordinal);
        var body = JsonDocument.Parse(text).RootElement;
        Assert.True(body.GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(body.GetProperty("etag").GetString(), response.Headers.ETag!.Tag);

        var row = await _k.UserRowAsync(user.Id);
        Assert.Equal(0, row.AccessFailedCount);
        Assert.Null(row.LockoutEnd);
        Assert.True(row.MustChangePassword);

        // old sessions are dead, the old password fails, the new one works (the lock is gone) and carries the flag
        Assert.Equal(HttpStatusCode.Unauthorized, (await web.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AuthHttp.BearerClient(fx.Factory, mobile.AccessToken).GetAsync(AuthHttp.Me, Ct)).StatusCode);
        await ProblemAssert.ProblemAsync(await fx.Anonymous().PostJsonAsync(AuthHttp.Refresh, new { refreshToken = mobile.RefreshToken }), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
        await ProblemAssert.ProblemAsync(await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password }), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        var oldSessions = await AuthHttp.SessionsOfAsync(fx, user.Id);
        Assert.Equal(2, oldSessions.Count);
        Assert.All(oldSessions, s => Assert.Equal(YapiMarket.Infrastructure.Identity.SessionRevocationReason.PasswordChanged, s.RevokedReason));
        var relogin = await fx.SignInMobileAsync(user with { Password = newPassword });
        var me = await BodyAsync(await AuthHttp.BearerClient(fx.Factory, relogin.AccessToken).GetAsync(AuthHttp.Me, Ct));
        Assert.True(me.GetProperty("mustChangePassword").GetBoolean());

        var audit = Assert.Single(await _k.AuditAsync(user.Id));
        Assert.Equal(("UserPasswordReset", manager.User.Id, "[]"), (audit.EventType, audit.Actor, audit.Changes));
    }

    [Fact]
    public async Task RevokeUserSessions_ends_every_session_keeps_the_account_and_audits_once()
    {
        var manager = await _k.CookieAsync(AuthRoles.Manager);
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);
        var mobile = await fx.SignInMobileAsync(user);
        var path = $"{Users}/{user.Id:D}/revoke-sessions";

        await ProblemAssert.ProblemAsync(await SendAsync(manager, HttpMethod.Post, $"{Users}/{Guid.NewGuid():D}/revoke-sessions"), HttpStatusCode.NotFound, "NOT_FOUND");
        var response = await SendAsync(manager, HttpMethod.Post, path);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await web.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AuthHttp.BearerClient(fx.Factory, mobile.AccessToken).GetAsync(AuthHttp.Me, Ct)).StatusCode);
        await ProblemAssert.ProblemAsync(await fx.Anonymous().PostJsonAsync(AuthHttp.Refresh, new { refreshToken = mobile.RefreshToken }), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
        Assert.All(await AuthHttp.SessionsOfAsync(fx, user.Id), s => Assert.Equal(YapiMarket.Infrastructure.Identity.SessionRevocationReason.AdminRevoked, s.RevokedReason));
        Assert.True((await _k.UserRowAsync(user.Id)).IsActive);
        _ = await fx.SignInMobileAsync(user); // the password still works

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(manager, HttpMethod.Post, path)).StatusCode); // repeatable
        Assert.Equal(["UserSessionsRevoked", "UserSessionsRevoked"], (await _k.AuditAsync(user.Id)).Select(r => r.EventType).ToArray());
    }

    // ---------- session stamp (F11) ----------

    [Fact]
    public async Task A_rotated_security_stamp_kills_cookie_jwt_and_refresh_even_when_nothing_was_revoked()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Warehouse]);
        var web = await fx.SignInWebAsync(user);
        var mobile = await fx.SignInMobileAsync(user);
        Assert.Equal(HttpStatusCode.OK, (await web.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);

        await using (var db = fx.Db.CreateContext())
        {
            await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, Guid.NewGuid().ToString("N")), Ct);
        }

        Assert.Null((await AuthHttp.SessionAsync(fx, mobile.SessionId)).RevokedAt); // nothing revoked, only the stamp moved
        Assert.Equal(HttpStatusCode.Unauthorized, (await web.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AuthHttp.BearerClient(fx.Factory, mobile.AccessToken).GetAsync(AuthHttp.Me, Ct)).StatusCode);
        await ProblemAssert.ProblemAsync(await fx.Anonymous().PostJsonAsync(AuthHttp.Refresh, new { refreshToken = mobile.RefreshToken }), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
    }

    [Fact]
    public async Task A_session_created_with_a_stale_stamp_is_never_valid_and_login_stores_the_stamp_read_at_the_password_check()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Warehouse]);
        var mobile = await fx.SignInMobileAsync(user);
        var stamp = (await _k.UserRowAsync(user.Id)).SecurityStamp;
        Assert.Equal(stamp, (await AuthHttp.SessionAsync(fx, mobile.SessionId)).UserSecurityStamp);

        await using var scope = fx.Factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuthSessionStore>();
        var validator = scope.ServiceProvider.GetRequiredService<SessionValidator>();
        var now = DateTimeOffset.UtcNow;
        NewAuthSession Session(string s) => new(user.Id, YapiMarket.Application.Auth.AuthChannel.Web, null, null, now, now.AddHours(8), now.AddHours(12), s);

        // what a login that read the OLD stamp before a reset and inserted its session after it would produce
        var stale = await store.CreateSessionAsync(Session("old-stamp-before-the-reset"), Ct);
        Assert.Null(await validator.ValidateAsync(stale, Ct));
        var current = await store.CreateSessionAsync(Session(stamp!), Ct);
        Assert.NotNull(await validator.ValidateAsync(current, Ct));
    }

    [Fact]
    public async Task A_login_with_the_old_password_racing_a_reset_never_leaves_a_usable_session()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        for (var round = 0; round < 6; round++)
        {
            var user = await fx.CreateUserAsync([AuthRoles.Sales]);
            // A login that certainly succeeds before the reset (the parallel ones below are timing dependent).
            var before = await fx.SignInMobileAsync(user);
            var reset = SendAsync(manager, HttpMethod.Post, $"{Users}/{user.Id:D}/reset-password", new { newPassword = "Raced-Pw-2026-" + round });
            var logins = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
                await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password }))).ToArray();
            await Task.WhenAll(logins.Cast<Task>().Append(reset));
            Assert.Equal(HttpStatusCode.OK, (await reset).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await AuthHttp.BearerClient(fx.Factory, before.AccessToken).GetAsync(AuthHttp.Me, Ct)).StatusCode);

            foreach (var login in logins)
            {
                var response = await login;
                if (response.StatusCode != HttpStatusCode.OK) continue; // refused: the reset won
                var issued = await ApiFixture.ParseMobileAsync(user, response);
                Assert.Equal(HttpStatusCode.Unauthorized, (await AuthHttp.BearerClient(fx.Factory, issued.AccessToken).GetAsync(AuthHttp.Me, Ct)).StatusCode);
                Assert.Equal(HttpStatusCode.Unauthorized, (await fx.Anonymous().PostJsonAsync(AuthHttp.Refresh, new { refreshToken = issued.RefreshToken })).StatusCode);
            }
        }
    }

    // ---------- the MustChangePassword gate ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task While_the_flag_is_set_only_me_changeOwnPassword_logout_and_the_token_operations_stay_open(bool cookie)
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var created = await _k.CreateViaApiAsync(manager, [AuthRoles.Warehouse]);
        var actor = cookie ? await _k.CookieAsync(created.User) : await _k.BearerAsync(created.User);

        var me = await BodyAsync(await actor.Client.GetAsync(AuthHttp.Me, Ct));
        Assert.True(me.GetProperty("mustChangePassword").GetBoolean());

        foreach (var path in new[] { "/api/v1/units", "/api/v1/stock/balances", "/api/v1/dashboard/summary", "/api/v1/audit-events", Users, "/api/v1/not-a-route" })
        {
            await ProblemAssert.ProblemAsync(await actor.Client.GetAsync(path, Ct), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED"); // before the permission check
        }

        await ProblemAssert.ProblemAsync(await SendAsync(actor, HttpMethod.Post, "/api/v1/sales", new { lines = Array.Empty<object>() }), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
        if (cookie)
        {
            var noXsrf = await actor.Client.SendAsync(Req(HttpMethod.Post, "/api/v1/sales", new { }), Ct);
            await ProblemAssert.ProblemAsync(noXsrf, HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID"); // the antiforgery check stays first
            var logout = await SendAsync(actor, HttpMethod.Post, AuthHttp.Logout);
            Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        }
        else
        {
            var refreshed = await fx.Anonymous().PostJsonAsync(AuthHttp.Refresh, new { refreshToken = actor.Mobile!.RefreshToken });
            Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode); // refresh stays open, the new token is still gated
            var next = await ApiFixture.ParseMobileAsync(created.User, refreshed);
            Assert.True((await BodyAsync(refreshed)).GetProperty("user").GetProperty("mustChangePassword").GetBoolean());
            await ProblemAssert.ProblemAsync(await AuthHttp.BearerClient(fx.Factory, next.AccessToken).GetAsync("/api/v1/units", Ct), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
            Assert.Equal(HttpStatusCode.NoContent, (await fx.Anonymous().PostJsonAsync(AuthHttp.Revoke, new { refreshToken = next.RefreshToken })).StatusCode);
        }
    }

    [Fact]
    public async Task A_manager_who_must_change_the_password_is_gated_before_the_permission_check_and_free_after_the_change()
    {
        var admin = await _k.BearerAsync(AuthRoles.Manager);
        var target = await _k.CreateViaApiAsync(admin, [AuthRoles.Manager]);
        var session = await _k.BearerAsync(target.User);

        await ProblemAssert.ProblemAsync(await session.Client.GetAsync(Users, Ct), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
        await ProblemAssert.ProblemAsync(await SendAsync(session, HttpMethod.Post, Users, new { userName = "q", displayName = "q", roles = new[] { "Sales" }, initialPassword = "xxxxxxxxxxxx" }), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");

        var changed = await SendAsync(session, HttpMethod.Post, Password, new { currentPassword = target.User.Password, newPassword = "Fresh-Manager-Pw-2026" });
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await session.Client.GetAsync(Users, Ct)).StatusCode); // same session, gate gone
        var me = await BodyAsync(await session.Client.GetAsync(AuthHttp.Me, Ct));
        Assert.False(me.GetProperty("mustChangePassword").GetBoolean());
    }

    // ---------- changeOwnPassword ----------

    [Fact]
    public async Task ChangeOwnPassword_keeps_the_current_session_revokes_the_others_and_audits_once()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Sales]);
        var current = await _k.BearerAsync(user);
        var other = await fx.SignInMobileAsync(user);
        var web = await fx.SignInWebAsync(user);
        const string newPassword = "Brand-New-Pw-2026";

        var response = await SendAsync(current, HttpMethod.Post, Password, new { currentPassword = user.Password, newPassword });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Ct));

        Assert.Equal(HttpStatusCode.OK, (await current.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode); // the current session survives
        Assert.Equal(HttpStatusCode.Unauthorized, (await AuthHttp.BearerClient(fx.Factory, other.AccessToken).GetAsync(AuthHttp.Me, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await web.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);
        var refreshed = await fx.Anonymous().PostJsonAsync(AuthHttp.Refresh, new { refreshToken = current.Mobile!.RefreshToken });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode); // the kept session's refresh token still works
        await ProblemAssert.ProblemAsync(await fx.Anonymous().PostJsonAsync(AuthHttp.Refresh, new { refreshToken = other.RefreshToken }), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");

        var row = await _k.UserRowAsync(user.Id);
        Assert.Equal(row.SecurityStamp, (await AuthHttp.SessionAsync(fx, current.Mobile!.SessionId)).UserSecurityStamp);
        Assert.Null((await AuthHttp.SessionAsync(fx, current.Mobile.SessionId)).RevokedAt);
        Assert.Equal(YapiMarket.Infrastructure.Identity.SessionRevocationReason.PasswordChanged, (await AuthHttp.SessionAsync(fx, other.SessionId)).RevokedReason);
        Assert.False(row.MustChangePassword);

        await ProblemAssert.ProblemAsync(await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password }), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        _ = await fx.SignInMobileAsync(user with { Password = newPassword });

        var audit = Assert.Single(await _k.AuditAsync(user.Id));
        Assert.Equal(("OwnPasswordChanged", user.Id, "[]"), (audit.EventType, audit.Actor, audit.Changes));
    }

    [Fact]
    public async Task ChangeOwnPassword_clears_the_flag_and_works_over_the_cookie_with_antiforgery()
    {
        var admin = await _k.BearerAsync(AuthRoles.Manager);
        var created = await _k.CreateViaApiAsync(admin, [AuthRoles.Shelf]);
        var web = await _k.CookieAsync(created.User);
        var body = new { currentPassword = created.User.Password, newPassword = "Cookie-New-Pw-2026" };

        var noXsrf = await web.Client.SendAsync(Req(HttpMethod.Post, Password, body), Ct);
        await ProblemAssert.ProblemAsync(noXsrf, HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        Assert.True((await _k.UserRowAsync(created.Id)).MustChangePassword);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(web, HttpMethod.Post, Password, body)).StatusCode);
        Assert.False((await BodyAsync(await web.Client.GetAsync(AuthHttp.Me, Ct))).GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await web.Client.GetAsync("/api/v1/units", Ct)).StatusCode);
    }

    [Fact]
    public async Task ChangeOwnPassword_wrong_current_password_is_400_on_currentPassword_and_counts_toward_the_lockout()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Sales]);
        var actor = await _k.BearerAsync(user);
        var good = "Another-Pw-2026-q";

        var first = await SendAsync(actor, HttpMethod.Post, Password, new { currentPassword = "wrong-1", newPassword = good });
        await ProblemAssert.ValidationAsync(first, "currentPassword");
        Assert.Equal(1, (await _k.UserRowAsync(user.Id)).AccessFailedCount);

        for (var i = 2; i <= 5; i++)
        {
            await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Post, Password, new { currentPassword = "wrong-" + i, newPassword = good }), "currentPassword");
        }

        Assert.NotNull((await _k.UserRowAsync(user.Id)).LockoutEnd); // the fifth wrong attempt started the lock
        // locked: even the right password is refused, and so is a login
        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Post, Password, new { currentPassword = user.Password, newPassword = good }), "currentPassword");
        await ProblemAssert.ProblemAsync(await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password }), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        Assert.Empty(await _k.AuditAsync(user.Id));
        Assert.Equal(HttpStatusCode.OK, (await actor.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode); // nothing changed, the session is intact
    }

    [Fact]
    public async Task ChangeOwnPassword_policy_media_type_size_and_unknown_members()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Sales]);
        var actor = await _k.BearerAsync(user);

        var rejected = await ProblemAssert.ProblemAsync(await SendAsync(actor, HttpMethod.Post, Password, new { currentPassword = user.Password, newPassword = user.UserName }), HttpStatusCode.BadRequest, "PASSWORD_REJECTED");
        Assert.Contains("ContainsUserName", rejected.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()));
        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Post, Password, new { currentPassword = user.Password }), "newPassword");
        await ProblemAssert.ValidationAsync(await SendAsync(actor, HttpMethod.Post, Password, new { currentPassword = user.Password, newPassword = "Valid-New-Pw-2026", extra = 1 }), "extra");
        await ProblemAssert.ProblemAsync(await actor.Client.PostRawAsync(Password, "{}", "text/plain"), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");
        var big = JsonSerializer.Serialize(new { currentPassword = user.Password, newPassword = new string('n', 4200) });
        await ProblemAssert.ProblemAsync(await actor.Client.PostRawAsync(Password, big, "application/json"), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.Empty(await _k.AuditAsync(user.Id));
        _ = await fx.SignInMobileAsync(user); // the password is unchanged
    }

    // ---------- atomicity ----------

    [Fact]
    public async Task A_failing_audit_append_rolls_the_whole_command_back_for_every_write()
    {
        await using var factory = new ApiFactory(fx, "Production")
        {
            ExtraServices = s =>
            {
                s.RemoveAll<IAuditLog>();
                s.AddScoped<IAuditLog, ThrowingAuditLog>();
            },
        };

        var manager = await _k.BearerAsync(await fx.CreateUserAsync([AuthRoles.Manager]), factory);
        var target = await fx.CreateUserAsync([AuthRoles.Warehouse]);
        var targetWeb = await fx.SignInWebAsync(target);
        var targetMobile = await fx.SignInMobileAsync(target);
        var before = await _k.UserRowAsync(target.Id);
        var path = $"{Users}/{target.Id:D}";
        var tag = await ETagAsync(manager, target.Id);
        var created = NewName("rb");

        async Task Fails(HttpResponseMessage response) => await ProblemAssert.ProblemAsync(response, HttpStatusCode.InternalServerError, "INTERNAL_ERROR");

        await Fails(await SendAsync(manager, HttpMethod.Put, path, new { displayName = "Changed" }, tag));
        await Fails(await SendAsync(manager, HttpMethod.Put, path + "/roles", new { roles = new[] { "Sales" } }, tag));
        await Fails(await SendAsync(manager, HttpMethod.Post, path + "/deactivate", ifMatch: tag));
        await Fails(await SendAsync(manager, HttpMethod.Post, path + "/reset-password", new { newPassword = "Rolled-Back-Pw-2026" }));
        await Fails(await SendAsync(manager, HttpMethod.Post, path + "/revoke-sessions"));
        await Fails(await SendAsync(manager, HttpMethod.Post, Users, new { userName = created, displayName = "RB", roles = new[] { "Sales" }, initialPassword = NewPassword() }));
        var own = await BearerAsync(target, factory);
        await Fails(await SendAsync(own, HttpMethod.Post, Password, new { currentPassword = target.Password, newPassword = "Rolled-Back-Pw-2026" }));

        var after = await _k.UserRowAsync(target.Id);
        Assert.Equal((before.DisplayName, before.IsActive, before.SecurityStamp, before.PasswordHash, before.MustChangePassword),
            (after.DisplayName, after.IsActive, after.SecurityStamp, after.PasswordHash, after.MustChangePassword));
        Assert.Equal(["Warehouse"], await _k.RolesOfAsync(target.Id));
        Assert.All(await AuthHttp.SessionsOfAsync(fx, target.Id), s => Assert.Null(s.RevokedAt)); // no session was revoked
        Assert.Equal(HttpStatusCode.OK, (await targetWeb.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AuthHttp.BearerClient(fx.Factory, targetMobile.AccessToken).GetAsync(AuthHttp.Me, Ct)).StatusCode);
        Assert.Empty(await _k.AuditAsync(target.Id));
        await using var db = fx.Db.CreateContext();
        Assert.False(await db.Users.AnyAsync(u => u.UserName == created, Ct));
    }

    private Task<Actor> BearerAsync(TestUser user, ApiFactory factory) => _k.BearerAsync(user, factory);

    // ---------- secrets ----------

    [Fact]
    public async Task No_password_hash_or_stamp_reaches_the_logs_or_the_audit_rows()
    {
        var logs = new CapturingLoggerProvider();
        await using var factory = new ApiFactory(fx, "Production") { Logs = logs };
        var manager = await _k.BearerAsync(await fx.CreateUserAsync([AuthRoles.Manager]), factory);
        var secrets = new List<string>();

        var initial = "Init-Secret-" + Guid.NewGuid().ToString("N");
        var created = await SendAsync(manager, HttpMethod.Post, Users, new { userName = NewName("lg"), displayName = "Log Test", roles = new[] { "Sales" }, initialPassword = initial });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await BodyAsync(created)).GetProperty("userId").GetGuid();
        secrets.Add(initial);

        var reset = "Reset-Secret-" + Guid.NewGuid().ToString("N");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(manager, HttpMethod.Post, $"{Users}/{id:D}/reset-password", new { newPassword = reset })).StatusCode);
        secrets.Add(reset);
        await SendAsync(manager, HttpMethod.Post, $"{Users}/{id:D}/reset-password", new { newPassword = "weak-" + Guid.NewGuid().ToString("N")[..2] }); // PASSWORD_REJECTED

        var userName = (await _k.UserRowAsync(id)).UserName!;
        var self = await _k.BearerAsync(new TestUser(id, userName, reset, ["Sales"]), factory);
        var changed = "Changed-Secret-" + Guid.NewGuid().ToString("N");
        var wrong = "Wrong-Secret-" + Guid.NewGuid().ToString("N");
        await SendAsync(self, HttpMethod.Post, Password, new { currentPassword = wrong, newPassword = changed });
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(self, HttpMethod.Post, Password, new { currentPassword = reset, newPassword = changed })).StatusCode);
        secrets.AddRange([changed, wrong]);

        var row = await _k.UserRowAsync(id);
        secrets.AddRange([row.PasswordHash!, row.SecurityStamp!]);
        await using var db = fx.Db.CreateContext();
        secrets.AddRange(await db.AuthSessions.AsNoTracking().Where(s => s.UserId == id).Select(s => s.UserSecurityStamp).ToListAsync(Ct));

        var entries = string.Join('\n', logs.Entries);
        foreach (var secret in secrets.Where(s => s.Length > 8))
        {
            Assert.DoesNotContain(secret, entries, StringComparison.Ordinal);
        }

        var allChanges = string.Join('\n', await db.AuditEvents.AsNoTracking().Select(e => e.Changes).ToListAsync(Ct));
        foreach (var secret in secrets.Where(s => s.Length > 8))
        {
            Assert.DoesNotContain(secret, allChanges, StringComparison.Ordinal);
        }

        Assert.Equal(["UserCreated", "UserPasswordReset", "OwnPasswordChanged"], (await _k.AuditAsync(id)).Select(r => r.EventType).ToArray());
        Assert.NotEmpty(logs.Entries);
    }

    [Fact]
    public void Password_bodies_print_no_values()
    {
        Assert.DoesNotContain("Secret", new YapiMarket.Api.Auth.ChangePasswordBody("Secret1", "Secret2").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", new YapiMarket.Api.Auth.NewPasswordBody("Secret1").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", new YapiMarket.Api.Auth.CreateUserBody("u", "U", ["Sales"], "Secret1").ToString(), StringComparison.Ordinal);
    }
}
