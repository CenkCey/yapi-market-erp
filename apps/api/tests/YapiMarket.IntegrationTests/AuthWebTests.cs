using System.Net;
using System.Text.Json;
using YapiMarket.Api.Auth;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

// Web channel (cookie session) over the real pipeline: real users, real hasher, real cookies, LocalDB with RCSI ON.
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class AuthWebTests(ApiFixture fx)
{
    // ---------- csrf bootstrap and cookie attributes (T8) ----------

    [Fact]
    public async Task Csrf_endpoint_sets_the_antiforgery_cookie_pair_with_contract_attributes()
    {
        var client = ApiFixture.NewClient(fx.Factory, handleCookies: false);
        var response = await client.GetAsync(AuthHttp.Csrf);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var xsrf = ApiFixture.SetCookieLine(response, AuthConstants.XsrfCookieName)!;
        var af = ApiFixture.SetCookieLine(response, AuthConstants.AntiforgeryCookieName)!;
        Assert.NotNull(xsrf);
        Assert.NotNull(af);

        // Readable request token: Secure, Path=/, SameSite=Strict, NOT HttpOnly, no Domain, browser-session lifetime.
        AssertHost(xsrf);
        Assert.DoesNotContain("httponly", xsrf, StringComparison.OrdinalIgnoreCase);
        // HttpOnly cookie token.
        AssertHost(af);
        Assert.Contains("httponly", af, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertHost(string setCookie)
    {
        Assert.StartsWith("__Host-", setCookie);
        Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires=", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("max-age=", setCookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Login_sets_a_host_prefixed_httponly_secure_strict_browser_session_cookie()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Warehouse]);
        var client = ApiFixture.NewClient(fx.Factory, handleCookies: false);
        var xsrfResponse = await client.GetAsync(AuthHttp.Csrf);
        var xsrf = ApiFixture.SetCookieValue(xsrfResponse, AuthConstants.XsrfCookieName)!;
        var afCookie = ApiFixture.SetCookieValue(xsrfResponse, AuthConstants.AntiforgeryCookieName)!;

        var request = new HttpRequestMessage(HttpMethod.Post, AuthHttp.Login) { Content = JsonContent(new { userName = user.UserName, password = user.Password }) };
        request.Headers.Add("X-XSRF-TOKEN", xsrf);
        request.Headers.Add("Cookie", $"{AuthConstants.XsrfCookieName}={xsrf}; {AuthConstants.AntiforgeryCookieName}={afCookie}");
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var session = ApiFixture.SetCookieLine(response, AuthConstants.CookieName)!;
        Assert.NotNull(session);
        AssertHost(session);
        Assert.Contains("httponly", session, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        // A NEW readable request token bound to the new identity is issued.
        var newXsrf = ApiFixture.SetCookieValue(response, AuthConstants.XsrfCookieName);
        Assert.NotNull(newXsrf);
        Assert.NotEqual(xsrf, newXsrf);

        // The response body is the current user; it never contains a token.
        var body = (await ApiFixture.JsonAsync(response)).RootElement;
        Assert.Equal(["displayName", "mustChangePassword", "permissions", "roles", "userId", "userName"], body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(user.UserName, body.GetProperty("userName").GetString());
        Assert.Equal(["Warehouse"], body.GetProperty("roles").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["Catalog.Read", "GoodsReceipt.Confirm", "Replenishment.Fulfil", "Stock.Count.Warehouse", "Stock.Read", "Support.Submit"], body.GetProperty("permissions").EnumerateArray().Select(e => e.GetString()));
    }

    private static StringContent JsonContent(object o) => new(JsonSerializer.Serialize(o), System.Text.Encoding.UTF8, "application/json");

    // ---------- /me ----------

    [Fact]
    public async Task Me_returns_user_roles_in_adr_026_order_and_contract_permissions_for_cookie_and_bearer()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Sales, AuthRoles.Manager, AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);
        var mobile = await fx.SignInMobileAsync(user);

        foreach (var client in new[] { web.Client, AuthHttp.BearerClient(fx.Factory, mobile.AccessToken) })
        {
            var response = await client.GetAsync(AuthHttp.Me);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
            var me = (await ApiFixture.JsonAsync(response)).RootElement;
            Assert.Equal(user.Id, me.GetProperty("userId").GetGuid());
            Assert.Equal(["Manager", "Shelf", "Sales"], me.GetProperty("roles").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(["Audit.View", "Catalog.Manage", "Catalog.Read", "Discrepancy.Resolve", "GoodsReceipt.Confirm", "OpeningBalance.Post", "PO.CloseShort", "Procurement.Approve", "Replenishment.CancelRemainder", "Replenishment.Edit", "Replenishment.Fulfil", "Replenishment.Receive", "Reports.View", "Sales.Cancel", "Sales.Create", "Stock.Adjust.Approve", "Stock.Count.Shelf", "Stock.Count.Warehouse", "Stock.Read", "Supplier.Manage", "Support.Submit", "Support.ViewAll", "Users.Manage"], me.GetProperty("permissions").EnumerateArray().Select(e => e.GetString()));
            Assert.Equal(user.UserName, me.GetProperty("userName").GetString());
            Assert.False(string.IsNullOrWhiteSpace(me.GetProperty("displayName").GetString()));
        }
    }

    [Fact]
    public async Task Me_unauthenticated_is_401()
    {
        await ProblemAssert.ProblemAsync(await fx.Anonymous().GetAsync(AuthHttp.Me), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Role_change_is_live_for_cookie_and_bearer_sessions_T10()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Manager]);
        var web = await fx.SignInWebAsync(user);
        var mobile = await fx.SignInMobileAsync(user);
        var bearer = AuthHttp.BearerClient(fx.Factory, mobile.AccessToken);

        Assert.Equal(HttpStatusCode.OK, (await web.Client.GetAsync("/api/v1/units")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bearer.GetAsync("/api/v1/units")).StatusCode);

        // Role removed: the very next request of both existing sessions lacks the permission and /me shows no roles.
        await AuthHttp.SetRolesAsync(fx, user.Id);
        await ProblemAssert.ProblemAsync(await web.Client.GetAsync("/api/v1/units"), HttpStatusCode.Forbidden, "FORBIDDEN");
        await ProblemAssert.ProblemAsync(await bearer.GetAsync("/api/v1/units"), HttpStatusCode.Forbidden, "FORBIDDEN");
        var me = (await ApiFixture.JsonAsync(await bearer.GetAsync(AuthHttp.Me))).RootElement;
        Assert.Empty(me.GetProperty("roles").EnumerateArray());
        Assert.Empty(me.GetProperty("permissions").EnumerateArray());

        // Role granted again: live as well.
        await AuthHttp.SetRolesAsync(fx, user.Id, AuthRoles.Shelf);
        Assert.Equal(HttpStatusCode.OK, (await web.Client.GetAsync("/api/v1/units")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bearer.GetAsync("/api/v1/units")).StatusCode);
    }

    [Fact]
    public async Task Forbidden_problem_is_generic_and_names_no_permission_G10()
    {
        var response = await fx.ClientWithBearer().GetAsync("/api/v1/units");
        var root = await ProblemAssert.ProblemAsync(response, HttpStatusCode.Forbidden, "FORBIDDEN");
        Assert.DoesNotContain("Catalog", root.GetProperty("detail").GetString());
    }

    // ---------- login failures ----------

    [Fact]
    public async Task Wrong_credentials_are_401_INVALID_CREDENTIALS_with_bearer_challenge_and_no_cookie()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var client = ApiFixture.NewClient(fx.Factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(client);

        var response = await client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = "definitely-wrong" }, xsrf);

        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
        Assert.Null(ApiFixture.SetCookieLine(response, AuthConstants.CookieName));
        Assert.Empty(await AuthHttp.SessionsOfAsync(fx, user.Id));
    }

    [Fact]
    public async Task Login_user_name_is_case_insensitive_and_returns_the_lower_case_name()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var client = ApiFixture.NewClient(fx.Factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(client);

        var response = await client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName.ToUpperInvariant(), password = user.Password }, xsrf);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(user.UserName, (await ApiFixture.JsonAsync(response)).RootElement.GetProperty("userName").GetString());
    }

    // ---------- fixation, supersede (T9) ----------

    [Fact]
    public async Task Every_login_creates_a_new_session_and_cookie_and_supersedes_the_previous_one_T9()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var first = await fx.SignInWebAsync(user);
        var firstCookie = first.SessionCookie;
        Assert.Equal(HttpStatusCode.OK, (await first.Client.GetAsync("/api/v1/units")).StatusCode);

        // Same browser logs in again while the first session is still valid: needs a token bound to the current identity.
        var xsrf = await ApiFixture.FetchXsrfAsync(first.Client);
        var login = await first.Client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = user.Password }, xsrf);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var secondCookie = ApiFixture.SetCookieValue(login, AuthConstants.CookieName)!;
        Assert.NotEqual(firstCookie, secondCookie);

        var sessions = await AuthHttp.SessionsOfAsync(fx, user.Id);
        Assert.Equal(2, sessions.Count);
        Assert.NotEqual(sessions[0].Id, sessions[1].Id);
        Assert.Equal("Superseded", sessions[0].RevokedReason?.ToString());
        Assert.Null(sessions[1].RevokedAt);

        // The pre-login cookie is dead, the new one works.
        await ProblemAssert.ProblemAsync(await AuthHttp.RawCookieClient(fx.Factory, firstCookie).GetAsync("/api/v1/units"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Equal(HttpStatusCode.OK, (await AuthHttp.RawCookieClient(fx.Factory, secondCookie).GetAsync("/api/v1/units")).StatusCode);
    }

    [Fact]
    public async Task Failed_login_with_a_valid_cookie_leaves_the_existing_session_untouched()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);
        var xsrf = await ApiFixture.FetchXsrfAsync(web.Client);

        var failed = await web.Client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = "wrong-password" }, xsrf);
        await ProblemAssert.ProblemAsync(failed, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");

        var sessions = await AuthHttp.SessionsOfAsync(fx, user.Id);
        Assert.Single(sessions);
        Assert.Null(sessions[0].RevokedAt);
        Assert.Equal(HttpStatusCode.OK, (await web.Client.GetAsync("/api/v1/units")).StatusCode);
    }

    [Fact]
    public async Task A_cookie_value_presented_before_login_is_not_accepted_as_a_session()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var other = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));

        // An attacker plants somebody else's valid session cookie value in the victim's jar, then the victim logs in.
        var client = AuthHttp.RawCookieClient(fx.Factory, other.SessionCookie);
        var response = await client.GetAsync("/api/v1/units");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode); // sanity: it is a valid cookie for the OTHER user

        var victim = await fx.SignInWebAsync(user);
        Assert.NotEqual(other.SessionCookie, victim.SessionCookie);
        var me = (await ApiFixture.JsonAsync(await victim.Client.GetAsync(AuthHttp.Me))).RootElement;
        Assert.Equal(user.Id, me.GetProperty("userId").GetGuid()); // the victim's session is the victim's, never the planted one
    }

    // ---------- logout (T3) ----------

    [Fact]
    public async Task Logout_revokes_the_session_expires_the_cookie_and_reissues_anonymous_tokens_T3()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);

        var response = await web.Client.PostWithXsrfAsync(AuthHttp.Logout, web.Xsrf);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var expired = ApiFixture.SetCookieLine(response, AuthConstants.CookieName)!;
        Assert.NotNull(expired);
        Assert.Matches(@"(?i)(expires=Thu, 01 Jan 1970|max-age=0)", expired);
        Assert.Contains("httponly", expired, StringComparison.OrdinalIgnoreCase);
        var newXsrf = ApiFixture.SetCookieValue(response, AuthConstants.XsrfCookieName);
        Assert.NotNull(newXsrf);
        Assert.NotEqual(web.Xsrf, newXsrf);

        var session = Assert.Single(await AuthHttp.SessionsOfAsync(fx, user.Id));
        Assert.Equal("Logout", session.RevokedReason?.ToString());
        Assert.Equal(user.Id, session.RevokedByUserId);

        // The old cookie is rejected immediately even if the browser kept it.
        var replay = await AuthHttp.RawCookieClient(fx.Factory, web.SessionCookie).GetAsync("/api/v1/units");
        await ProblemAssert.ProblemAsync(replay, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Logout_without_a_session_is_401_and_with_bearer_is_401_too()
    {
        var anonymous = ApiFixture.NewClient(fx.Factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(anonymous);
        var r1 = await anonymous.PostWithXsrfAsync(AuthHttp.Logout, xsrf);
        await ProblemAssert.ProblemAsync(r1, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");

        var mobile = await fx.SignInMobileAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        var r2 = await AuthHttp.BearerClient(fx.Factory, mobile.AccessToken).PostWithXsrfAsync(AuthHttp.Logout, null);
        await ProblemAssert.ProblemAsync(r2, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        // ...and the bearer session was NOT revoked by that call.
        Assert.False((await AuthHttp.SessionAsync(fx, mobile.SessionId)).RevokedAt.HasValue);
    }

    // ---------- CSRF (T7) ----------

    [Fact]
    public async Task Cookie_authenticated_unsafe_request_needs_a_valid_xsrf_header_else_403_CSRF_TOKEN_INVALID()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);
        var other = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));

        foreach (var bad in new string?[] { null, "", "not-a-token", new string('A', 3000), other.Xsrf })
        {
            // other.Xsrf is a perfectly valid token, but for another user and another cookie token.
            var response = await web.Client.PostWithXsrfAsync(AuthHttp.Logout, bad);
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        }

        Assert.False((await AuthHttp.SessionsOfAsync(fx, user.Id)).Single().RevokedAt.HasValue); // nothing happened

        var ok = await web.Client.PostWithXsrfAsync(AuthHttp.Logout, web.Xsrf);
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);
    }

    [Fact]
    public async Task Token_issued_before_login_does_not_validate_for_the_logged_in_identity()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var client = ApiFixture.NewClient(fx.Factory);
        var anonymousXsrf = await ApiFixture.FetchXsrfAsync(client);
        var login = await client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = user.Password }, anonymousXsrf);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var response = await client.PostWithXsrfAsync(AuthHttp.Logout, anonymousXsrf); // bound to the anonymous identity
        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
    }

    [Fact]
    public async Task Csrf_is_checked_before_the_route_exists_check_and_bearer_requests_are_exempt()
    {
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        await ProblemAssert.ProblemAsync(await web.Client.PostWithXsrfAsync("/api/v1/nope", null), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAssert.ProblemAsync(await web.Client.PostWithXsrfAsync("/api/v1/nope", web.Xsrf), HttpStatusCode.NotFound, "NOT_FOUND");

        // Bearer: no XSRF needed.
        var bearer = fx.ClientWithBearer(AuthRoles.Shelf);
        await ProblemAssert.ProblemAsync(await bearer.PostAsync("/api/v1/nope", null), HttpStatusCode.NotFound, "NOT_FOUND");
    }

    [Fact]
    public async Task Login_without_or_with_an_invalid_xsrf_header_is_403_before_anything_else()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var client = ApiFixture.NewClient(fx.Factory);
        await ApiFixture.FetchXsrfAsync(client);

        foreach (var bad in new string?[] { null, "", "garbage", new string('x', 5000) })
        {
            var response = await client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = user.Password }, bad);
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        }

        // No antiforgery cookies at all (login CSRF from a fresh browser): 403 as well, even with a plausible-looking header.
        var fresh = ApiFixture.NewClient(fx.Factory);
        await ProblemAssert.ProblemAsync(
            await fresh.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = user.Password }, "CfDJ8" + new string('A', 100)),
            HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        Assert.Empty(await AuthHttp.SessionsOfAsync(fx, user.Id));
    }

    [Fact]
    public async Task Form_encoded_login_is_415_with_a_valid_token_and_403_without()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var client = ApiFixture.NewClient(fx.Factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(client);
        var form = $"userName={user.UserName}&password={Uri.EscapeDataString(user.Password)}";

        await ProblemAssert.ProblemAsync(
            await client.PostRawAsync(AuthHttp.Login, form, "application/x-www-form-urlencoded", xsrf), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");
        await ProblemAssert.ProblemAsync(
            await client.PostRawAsync(AuthHttp.Login, form, "application/x-www-form-urlencoded", xsrf: null), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        Assert.Empty(await AuthHttp.SessionsOfAsync(fx, user.Id));
    }

    [Fact]
    public async Task Csrf_endpoint_binds_the_token_to_the_session_user_when_a_session_cookie_is_present()
    {
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        var fresh = await ApiFixture.FetchXsrfAsync(web.Client); // bound to the user

        var ok = await web.Client.PostWithXsrfAsync("/api/v1/nope", fresh);
        Assert.Equal(HttpStatusCode.NotFound, ok.StatusCode); // passed CSRF, then NOT_FOUND
    }

    // ---------- sessions and clocks ----------

    [Fact]
    public async Task Web_session_expires_after_8_hours_of_idleness_and_slides_with_activity_up_to_the_12_hour_cap()
    {
        var clock = new OffsetTimeProvider();
        await using var factory = new ApiFactory(fx, "Production") { Clock = clock };
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);

        // Idle expiry.
        var idle = await fx.SignInWebAsync(user, factory);
        Assert.Equal(HttpStatusCode.OK, (await idle.Client.GetAsync("/api/v1/units")).StatusCode);
        clock.Offset = TimeSpan.FromHours(8) + TimeSpan.FromMinutes(1);
        var expired = await idle.Client.GetAsync("/api/v1/units");
        await ProblemAssert.ProblemAsync(expired, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");

        // Sliding: activity at +7 h keeps the session alive at +14 h from login? No: the 12 h absolute cap ends it.
        clock.Offset = TimeSpan.Zero;
        var sliding = await fx.SignInWebAsync(user, factory);
        clock.Offset = TimeSpan.FromHours(7);
        Assert.Equal(HttpStatusCode.OK, (await sliding.Client.GetAsync("/api/v1/units")).StatusCode);
        clock.Offset = TimeSpan.FromHours(11); // idle was slid at +7 h (to +12 h, capped), still inside both windows
        Assert.Equal(HttpStatusCode.OK, (await sliding.Client.GetAsync("/api/v1/units")).StatusCode);
        clock.Offset = TimeSpan.FromHours(12) + TimeSpan.FromMinutes(1); // absolute cap reached although activity was recent
        await ProblemAssert.ProblemAsync(await sliding.Client.GetAsync("/api/v1/units"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");

        var row = (await AuthHttp.SessionsOfAsync(fx, user.Id)).Last();
        Assert.True(row.AbsoluteExpiresAt!.Value - row.CreatedAt == TimeSpan.FromHours(12));
    }

    [Fact]
    public async Task Web_session_lifetimes_in_the_database_are_8_hours_idle_and_12_hours_absolute()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);
        var row = Assert.Single(await AuthHttp.SessionsOfAsync(fx, user.Id));
        Assert.Equal(AuthChannel.Web.ToString(), row.Channel.ToString());
        Assert.Equal(TimeSpan.FromHours(8), row.IdleExpiresAt - row.CreatedAt);
        Assert.Equal(TimeSpan.FromHours(12), row.AbsoluteExpiresAt - row.CreatedAt);
        Assert.NotNull(web.SessionCookie);
    }

    [Fact]
    public async Task Client_ip_is_recorded_on_the_session()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var client = ApiFixture.NewClient(fx.Factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(client);
        var response = await client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = user.Password }, xsrf, remoteIp: "203.0.113.9");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("203.0.113.9", Assert.Single(await AuthHttp.SessionsOfAsync(fx, user.Id)).CreatedIp);
    }
}
