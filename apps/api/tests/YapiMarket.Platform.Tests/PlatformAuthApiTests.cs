using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Platform.Api;
using YapiMarket.Platform.Infrastructure;

namespace YapiMarket.Platform.Tests;

/// <summary>ADR-057 P3 S2: the vendor host over a throwaway LocalDB database (never YapiMarket_Dev), through WebApplicationFactory.</summary>
[Trait("Category", "LocalDb")]
public sealed class PlatformAuthApiTests : IClassFixture<PlatformDbFixture>, IAsyncLifetime
{
    private const string Auth = PClient.Base;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly PlatformDbFixture _fx;
    private readonly CaptureLogs _logs = new();
    private PlatformFactory _factory = null!;

    public PlatformAuthApiTests(PlatformDbFixture fx) => _fx = fx;

    public ValueTask InitializeAsync()
    {
        _factory = new PlatformFactory(_fx.Db.ConnectionString, _fx.Time, logs: _logs);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static async Task ProblemAsync(HttpResponseMessage r, HttpStatusCode status, string code)
    {
        Assert.Equal(status, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        var json = await PClient.JsonAsync(r);
        Assert.Equal(code, json.GetProperty("code").GetString());
        Assert.Equal((int)status, json.GetProperty("status").GetInt32());
        Assert.Equal("urn:yapimarket:platform-problem:" + code.ToLowerInvariant().Replace('_', '-'), json.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(json.GetProperty("traceId").GetString()));
        Assert.Contains("no-store", r.Headers.CacheControl?.ToString());
    }

    // ---------- csrf and cookies ----------

    [Fact]
    public async Task Csrf_issues_the_two_platform_antiforgery_cookies_with_their_own_names_and_flags()
    {
        var c = _factory.NewClient();
        var response = await c.CsrfAsync();
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookies = response.Headers.GetValues("Set-Cookie").ToList();
        var paf = Assert.Single(cookies, x => x.StartsWith("__Host-ym_paf=", StringComparison.Ordinal));
        var token = Assert.Single(cookies, x => x.StartsWith("__Host-XSRF-PLATFORM=", StringComparison.Ordinal));
        Assert.All(new[] { paf, token }, x => { Assert.Contains("secure", x, StringComparison.OrdinalIgnoreCase); Assert.Contains("samesite=strict", x, StringComparison.OrdinalIgnoreCase); Assert.Contains("path=/", x, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("domain=", x, StringComparison.OrdinalIgnoreCase); });
        Assert.Contains("httponly", paf, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("httponly", token, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(cookies, x => x.StartsWith("__Host-ym_af=", StringComparison.Ordinal) || x.StartsWith("__Host-XSRF-TOKEN=", StringComparison.Ordinal)); // the company names
        Assert.NotNull(c.Xsrf);
    }

    [Fact]
    public async Task Login_sets_a_host_prefixed_httponly_secure_strict_session_cookie_and_returns_no_ids_hashes_or_stamps()
    {
        var name = await _fx.NewAgentAsync(mustChange: true);
        var c = _factory.NewClient();
        await c.CsrfAsync();
        var response = await c.LoginAsync(name, PlatformDbFixture.Strong);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), x => x.StartsWith("__Host-ym_platform=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires=", cookie, StringComparison.OrdinalIgnoreCase); // browser-session cookie
        Assert.DoesNotContain("max-age=", cookie, StringComparison.OrdinalIgnoreCase);

        var text = await response.Content.ReadAsStringAsync(Ct);
        var json = JsonDocument.Parse(text).RootElement;
        Assert.Equal(["displayName", "mfaEnabled", "mustChangePassword", "role", "userName"], json.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(name, json.GetProperty("userName").GetString());
        Assert.Equal("SupportAgent", json.GetProperty("role").GetString());
        Assert.True(json.GetProperty("mustChangePassword").GetBoolean());
        var user = await _fx.UserAsync(name);
        Assert.DoesNotContain(user.Id.ToString("D"), text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(user.PasswordHash, text);
        Assert.DoesNotContain(user.SecurityStamp, text);
        Assert.Equal(HttpStatusCode.OK, (await c.MeAsync()).StatusCode);
    }

    [Fact]
    public async Task Login_logout_and_change_password_need_the_platform_csrf_token_and_ignore_the_company_header()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.CsrfAsync();
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/login", new { userName = name, password = PlatformDbFixture.Strong }, xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/login", new { userName = name, password = PlatformDbFixture.Strong }, header: "X-XSRF-TOKEN"), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID"); // the company header name
        c.Xsrf = "garbage";
        await ProblemAsync(await c.LoginAsync(name, PlatformDbFixture.Strong), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await c.CsrfAsync();
        Assert.Equal(HttpStatusCode.OK, (await c.LoginAsync(name, PlatformDbFixture.Strong)).StatusCode);

        // authenticated unsafe operations: CSRF 403 comes before the body and the operation
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = PlatformDbFixture.Strong, newPassword = "Another-Strong-Pw-1!" }, xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/logout", xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        Assert.Equal(HttpStatusCode.OK, (await c.MeAsync()).StatusCode); // nothing happened
        Assert.Equal((int)HttpStatusCode.NoContent, (int)(await c.SendAsync(HttpMethod.Post, Auth + "/logout")).StatusCode);
    }

    [Fact]
    public async Task A_token_issued_before_login_does_not_validate_after_login_or_logout_because_tokens_are_bound_to_the_identity()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.CsrfAsync();
        var anonymousToken = c.Xsrf;
        Assert.Equal(HttpStatusCode.OK, (await c.LoginAsync(name, PlatformDbFixture.Strong)).StatusCode); // login CSRF uses the anonymous token; the response issues the user-bound one
        Assert.NotEqual(anonymousToken, c.Xsrf);
        c.Xsrf = anonymousToken;
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/logout"), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
    }

    // ---------- credentials ----------

    [Fact]
    public async Task Every_credential_refusal_is_the_same_401_so_no_account_state_is_revealed()
    {
        var locked = await _fx.NewAgentAsync();
        var disabled = await _fx.NewAgentAsync();
        await _fx.SqlAsync($"UPDATE platform.PlatformUsers SET IsActive = 0 WHERE UserName = '{disabled}'");
        var c = _factory.NewClient();
        await c.CsrfAsync();
        for (var i = 0; i < 5; i++) await c.LoginAsync(locked, "Wrong-" + i + "-password");

        var answers = new List<string>();
        foreach (var (user, pw) in new[]
                 {
                     ("nobody.here", PlatformDbFixture.Strong), (await _fx.NewAgentAsync(), "Wrong-password-1"), (disabled, PlatformDbFixture.Strong),
                     (locked, PlatformDbFixture.Strong), ("bad name!", "x"),
                 })
        {
            var r = await c.LoginAsync(user, pw);
            await ProblemAsync(r, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
            Assert.False(r.Headers.Contains("WWW-Authenticate"));
            var json = await PClient.JsonAsync(r);
            Assert.DoesNotContain(r.Headers, h => h.Key == "Set-Cookie"); // a refusal creates no session and issues no cookie
            answers.Add(json.GetProperty("title").GetString() + "|" + json.GetProperty("detail").GetString());
        }

        Assert.Single(answers.Distinct());
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_even_against_the_right_password_until_the_lockout_expires()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.CsrfAsync();
        for (var i = 0; i < 5; i++)
        {
            await ProblemAsync(await c.LoginAsync(name, "Wrong-" + i + "-password"), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        }

        await ProblemAsync(await c.LoginAsync(name, PlatformDbFixture.Strong), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        var user = await _fx.UserAsync(name);
        Assert.NotNull(user.LockoutEnd);
        Assert.Equal(0, user.AccessFailedCount);

        _fx.Time.Advance(TimeSpan.FromMinutes(14));
        await ProblemAsync(await c.LoginAsync(name, PlatformDbFixture.Strong), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        _fx.Time.Advance(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await c.LoginAsync(name, PlatformDbFixture.Strong)).StatusCode);
        Assert.Equal(0, (await _fx.UserAsync(name)).AccessFailedCount);
    }

    [Fact]
    public async Task Parallel_wrong_guesses_always_lock_the_account_at_the_threshold_and_a_later_correct_guess_fails()
    {
        // The reservation is ONE atomic UPDATE (count + lock decision + OUTPUT), so no increment is ever lost: twelve parallel wrong guesses always end locked.
        var name = await _fx.NewAgentAsync();
        var clients = Enumerable.Range(0, 12).Select(_ => _factory.NewClient()).ToList();
        foreach (var x in clients) await x.CsrfAsync();
        var results = await Task.WhenAll(clients.Select((x, i) => x.LoginAsync(name, "Wrong-" + i + "-password")));
        Assert.All(results, r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
        var user = await _fx.UserAsync(name);
        Assert.NotNull(user.LockoutEnd);
        Assert.Equal(0, user.AccessFailedCount); // the reservation that crossed the threshold wrapped the counter
        var late = _factory.NewClient();
        await late.CsrfAsync();
        await ProblemAsync(await late.LoginAsync(name, PlatformDbFixture.Strong), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
    }

    [Fact]
    public async Task A_correct_guess_among_parallel_wrong_ones_wins_at_most_once_and_the_account_is_unlocked_only_if_it_won()
    {
        // A correct password on the very reservation that crossed the threshold undoes that lock (by design: the fifth real check succeeded); every other ordering ends locked.
        for (var round = 0; round < 3; round++)
        {
            var name = await _fx.NewAgentAsync();
            var clients = Enumerable.Range(0, 12).Select(_ => _factory.NewClient()).ToList();
            foreach (var x in clients) await x.CsrfAsync();
            var results = await Task.WhenAll(clients.Select((x, i) => x.LoginAsync(name, i == 11 ? PlatformDbFixture.Strong : "Wrong-" + i + "-password")));
            var wins = results.Count(r => r.StatusCode == HttpStatusCode.OK);
            Assert.True(wins <= 1);
            Assert.True((await _fx.UserAsync(name)).LockoutEnd is not null || wins == 1);
        }
    }

    [Fact]
    public async Task Login_validates_media_type_and_body()
    {
        var c = _factory.NewClient();
        await c.CsrfAsync();
        var text = new HttpRequestMessage(HttpMethod.Post, Auth + "/login") { Content = new StringContent("{}", System.Text.Encoding.UTF8, "text/plain") };
        text.Headers.TryAddWithoutValidation(PlatformConstants.XsrfHeaderName, c.Xsrf);
        await ProblemAsync(await c.Http.SendAsync(text, Ct), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");
        foreach (var raw in new[] { "{", "[]", "null", "", "{\"userName\":\"a\"}", "{\"userName\":null,\"password\":\"x\"}", "{\"userName\":\"a\",\"password\":\"x\",\"extra\":1}", "{\"userName\":\"a\",\"userName\":\"b\",\"password\":\"x\"}", "{\"userName\":\"a\",\"password\":\"" + new string('x', 5000) + "\"}" })
        {
            await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/login", raw: raw), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        }
    }

    // ---------- sessions ----------

    [Fact]
    public async Task Unauthenticated_calls_are_401_and_unknown_routes_are_404()
    {
        var c = _factory.NewClient();
        await ProblemAsync(await c.MeAsync(), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/logout"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED"); // 401 before CSRF
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = "a", newPassword = "b" }), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/api/platform/v1/support-requests"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");

        var name = await _fx.NewAgentAsync();
        await c.SignInAsync(name, PlatformDbFixture.Strong);
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/api/platform/v1/no-such-route"), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/api/v1/auth/me"), HttpStatusCode.NotFound, "NOT_FOUND"); // no company route here either
    }

    [Fact]
    public async Task A_renamed_or_foreign_cookie_is_401_and_the_real_cookie_works()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(name, PlatformDbFixture.Strong);
        var value = c.SessionCookieValue!;
        var other = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        foreach (var cookieName in new[] { "__Host-ym_session", "ym_platform", "__Host-ym_platform2", "__Host-ym_af" })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, Auth + "/me");
            request.Headers.TryAddWithoutValidation("Cookie", cookieName + "=" + value);
            await ProblemAsync(await other.SendAsync(request, Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        }

        var good = new HttpRequestMessage(HttpMethod.Get, Auth + "/me");
        good.Headers.TryAddWithoutValidation("Cookie", "__Host-ym_platform=" + value);
        Assert.Equal(HttpStatusCode.OK, (await other.SendAsync(good, Ct)).StatusCode);

        var tampered = new HttpRequestMessage(HttpMethod.Get, Auth + "/me");
        tampered.Headers.TryAddWithoutValidation("Cookie", "__Host-ym_platform=" + value[..^4] + "AAAA");
        await ProblemAsync(await other.SendAsync(tampered, Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task A_known_route_with_another_method_is_405_with_Allow_after_authentication_and_unknown_routes_are_404()
    {
        var c = _factory.NewClient();
        await ProblemAsync(await c.SendAsync(HttpMethod.Put, Auth + "/me"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        var name = await _fx.NewAgentAsync();
        await c.SignInAsync(name, PlatformDbFixture.Strong);
        var wrong = await c.SendAsync(HttpMethod.Get, Auth + "/logout");
        await ProblemAsync(wrong, HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");
        Assert.Equal("POST", string.Join(",", wrong.Content.Headers.Allow));
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, Auth + "/LOGIN/"), HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, Auth + "/nothing"), HttpStatusCode.NotFound, "NOT_FOUND");
    }

    [Fact]
    public async Task The_csrf_check_and_the_gate_follow_the_matched_endpoint_not_the_spelling_of_the_path()
    {
        var name = await _fx.NewAgentAsync(mustChange: true);
        var c = _factory.NewClient();
        await c.CsrfAsync();
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, "/API/PLATFORM/V1/AUTH/LOGIN/", new { userName = name, password = PlatformDbFixture.Strong }, xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID"); // login CSRF also for another spelling
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(HttpMethod.Post, "/api/platform/v1/auth/login/", new { userName = name, password = PlatformDbFixture.Strong })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(HttpMethod.Get, "/API/Platform/V1/Auth/ME/")).StatusCode); // allowed by name while the password change is pending
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, "/API/PLATFORM/V1/AUTH/LOGOUT", xsrf: false), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/API/PLATFORM/V1/AUTH/csrf/x"), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED"); // an unmatched route is gated
    }

    /// <summary>
    /// Accepted residual (documented, ADR-057 P3 review): an unknown or locked account burns ONE hash verification and skips the reservation and reset statements, so a real
    /// account takes a few database round trips longer; the answers are byte-identical, only the latency can hint, and the login rate limit bounds the probing.
    /// This test pins the identical answers; it deliberately does not assert timing.
    /// </summary>
    [Fact]
    public async Task Unknown_and_real_accounts_get_byte_identical_login_refusals()
    {
        var real = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.CsrfAsync();
        var a = await (await c.LoginAsync("nobody.at.all", "Wrong-password-1")).Content.ReadAsStringAsync(Ct);
        var b = await (await c.LoginAsync(real, "Wrong-password-1")).Content.ReadAsStringAsync(Ct);
        static string Strip(string s) => System.Text.RegularExpressions.Regex.Replace(s, "\"traceId\":\"[^\"]*\"", "");
        Assert.Equal(Strip(a), Strip(b));
    }

    [Fact]
    public async Task A_bearer_token_is_never_an_identity_here()
    {
        var c = _factory.NewClient();
        var request = new HttpRequestMessage(HttpMethod.Get, Auth + "/me");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer eyJhbGciOiJIUzI1NiJ9.e30.x");
        await ProblemAsync(await c.Http.SendAsync(request, Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Logout_revokes_the_server_session_so_a_copied_cookie_stops_working()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(name, PlatformDbFixture.Strong);
        var copy = c.SessionCookieValue!;
        Assert.Equal(HttpStatusCode.NoContent, (await c.SendAsync(HttpMethod.Post, Auth + "/logout")).StatusCode);
        await ProblemAsync(await c.MeAsync(), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");

        var replay = new HttpRequestMessage(HttpMethod.Get, Auth + "/me");
        replay.Headers.TryAddWithoutValidation("Cookie", "__Host-ym_platform=" + copy);
        var bare = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        await ProblemAsync(await bare.SendAsync(replay, Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        var id = (await _fx.UserAsync(name)).Id;
        await using var db = _fx.NewContext();
        Assert.Equal("Logout", (await db.Sessions.AsNoTracking().SingleAsync(s => s.PlatformUserId == id, Ct)).RevokedReason);
    }

    [Fact]
    public async Task A_new_login_supersedes_the_session_that_accompanied_it()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(name, PlatformDbFixture.Strong);
        var first = c.SessionCookieValue!;
        Assert.Equal(HttpStatusCode.OK, (await c.LoginAsync(name, PlatformDbFixture.Strong)).StatusCode);
        Assert.NotEqual(first, c.SessionCookieValue);
        var bare = _factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
        var old = new HttpRequestMessage(HttpMethod.Get, Auth + "/me");
        old.Headers.TryAddWithoutValidation("Cookie", "__Host-ym_platform=" + first);
        await ProblemAsync(await bare.SendAsync(old, Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Equal(HttpStatusCode.OK, (await c.MeAsync()).StatusCode);
    }

    [Fact]
    public async Task Idle_expiry_without_requests_and_absolute_expiry_with_requests_both_end_the_session()
    {
        var a = await _fx.NewAgentAsync();
        var quiet = _factory.NewClient();
        await quiet.SignInAsync(a, PlatformDbFixture.Strong);
        _fx.Time.Advance(TimeSpan.FromHours(8));
        await ProblemAsync(await quiet.MeAsync(), HttpStatusCode.Unauthorized, "UNAUTHENTICATED"); // idle expiry is exclusive: exactly 8 h is over

        var b = await _fx.NewAgentAsync();
        var busy = _factory.NewClient();
        await busy.SignInAsync(b, PlatformDbFixture.Strong);
        for (var hour = 5; hour <= 10; hour += 5)
        {
            _fx.Time.Advance(TimeSpan.FromHours(5));
            Assert.Equal(HttpStatusCode.OK, (await busy.MeAsync()).StatusCode); // t = 5 h, 10 h; each slides the idle expiry by up to 8 h
        }

        _fx.Time.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await busy.MeAsync()).StatusCode); // t = 12 h - 1 s: inside the cap
        _fx.Time.Advance(TimeSpan.FromSeconds(1));
        await ProblemAsync(await busy.MeAsync(), HttpStatusCode.Unauthorized, "UNAUTHENTICATED"); // t = 12 h: absolute cap reached although recently active
        await using var db = _fx.NewContext();
        var user = await _fx.UserAsync(b);
        var session = await db.Sessions.AsNoTracking().SingleAsync(s => s.PlatformUserId == user.Id, Ct);
        Assert.True(session.IdleExpiresAt <= session.AbsoluteExpiresAt); // the slide never goes past the cap
        Assert.Equal(TimeSpan.FromHours(12), session.AbsoluteExpiresAt - session.CreatedAt);
    }

    [Fact]
    public async Task A_security_stamp_change_a_deactivation_or_a_revocation_invalidates_the_session_on_the_next_request()
    {
        foreach (var sql in new[]
                 {
                     "UPDATE platform.PlatformUsers SET SecurityStamp = 'rotated' WHERE UserName = '{0}'",
                     "UPDATE platform.PlatformUsers SET IsActive = 0 WHERE UserName = '{0}'",
                     "UPDATE platform.PlatformSessions SET RevokedAt = SYSUTCDATETIME() WHERE PlatformUserId = (SELECT Id FROM platform.PlatformUsers WHERE UserName = '{0}')",
                 })
        {
            var name = await _fx.NewAgentAsync();
            var c = _factory.NewClient();
            await c.SignInAsync(name, PlatformDbFixture.Strong);
            Assert.Equal(HttpStatusCode.OK, (await c.MeAsync()).StatusCode);
            await _fx.SqlAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, sql, name));
            await ProblemAsync(await c.MeAsync(), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        }
    }

    // ---------- MustChangePassword gate and changeOwnPassword ----------

    [Fact]
    public async Task While_MustChangePassword_is_set_only_me_password_logout_csrf_and_login_are_allowed()
    {
        var name = await _fx.NewAgentAsync(mustChange: true);
        var c = _factory.NewClient();
        await c.SignInAsync(name, PlatformDbFixture.Strong);
        Assert.Equal(HttpStatusCode.OK, (await c.MeAsync()).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await c.CsrfAsync()).StatusCode);
        await ProblemAsync(await c.SendAsync(HttpMethod.Get, "/api/platform/v1/support-requests"), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, "/api/platform/v1/anything"), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");

        Assert.Equal(HttpStatusCode.NoContent, (await c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = PlatformDbFixture.Strong, newPassword = "Brand-New-Strong-Pw-7!" })).StatusCode);
        Assert.False((await PClient.JsonAsync(await c.MeAsync())).GetProperty("mustChangePassword").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await c.SendAsync(HttpMethod.Get, "/api/platform/v1/support-requests")).StatusCode); // gate gone: the S3 route answers
    }

    [Fact]
    public async Task Change_password_checks_current_applies_the_policy_rotates_the_stamp_and_revokes_other_sessions()
    {
        const string next = "Brand-New-Strong-Pw-7!";
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        var other = _factory.NewClient();
        await c.SignInAsync(name, PlatformDbFixture.Strong);
        await other.SignInAsync(name, PlatformDbFixture.Strong);
        var before = await _fx.UserAsync(name);

        var wrong = await c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = "Not-the-password-1", newPassword = next });
        await ProblemAsync(wrong, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.True((await PClient.JsonAsync(wrong)).GetProperty("errors").TryGetProperty("currentPassword", out _));
        Assert.Equal(1, (await _fx.UserAsync(name)).AccessFailedCount); // counted toward lockout

        var weak = await c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = PlatformDbFixture.Strong, newPassword = "short" });
        await ProblemAsync(weak, HttpStatusCode.BadRequest, "PASSWORD_REJECTED");
        Assert.Contains("TooShort", (await PClient.JsonAsync(weak)).GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
        var same = await c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = PlatformDbFixture.Strong, newPassword = PlatformDbFixture.Strong });
        Assert.Contains("SameAsCurrent", (await PClient.JsonAsync(same)).GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));

        Assert.Equal(HttpStatusCode.NoContent, (await c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = PlatformDbFixture.Strong, newPassword = next })).StatusCode);
        var after = await _fx.UserAsync(name);
        Assert.NotEqual(before.PasswordHash, after.PasswordHash);
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        Assert.False(after.MustChangePassword);
        Assert.Equal(0, after.AccessFailedCount);
        Assert.Equal(HttpStatusCode.OK, (await c.MeAsync()).StatusCode); // the current session follows the new stamp
        await using (var dbs = _fx.NewContext())
        {
            var row = await dbs.Sessions.AsNoTracking().OrderByDescending(s => s.CreatedAt).FirstAsync(s => s.PlatformUserId == after.Id && s.RevokedAt == null, Ct);
            Assert.Equal(after.SecurityStamp, row.UserSecurityStamp); // the kept session moved to the FRESH stamp, which differs from the old one
            Assert.NotEqual(before.SecurityStamp, row.UserSecurityStamp);
        }

        await ProblemAsync(await other.MeAsync(), HttpStatusCode.Unauthorized, "UNAUTHENTICATED"); // every other session is revoked

        var fresh = _factory.NewClient();
        await fresh.CsrfAsync();
        await ProblemAsync(await fresh.LoginAsync(name, PlatformDbFixture.Strong), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        Assert.Equal(HttpStatusCode.OK, (await fresh.LoginAsync(name, next)).StatusCode);
    }

    [Fact]
    public async Task Wrong_current_passwords_in_change_password_lock_the_account_like_wrong_logins()
    {
        var name = await _fx.NewAgentAsync();
        var c = _factory.NewClient();
        await c.SignInAsync(name, PlatformDbFixture.Strong);
        for (var i = 0; i < 5; i++)
        {
            await c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = "Wrong-" + i + "-password", newPassword = "Brand-New-Strong-Pw-7!" });
        }

        Assert.NotNull((await _fx.UserAsync(name)).LockoutEnd);
        var r = await c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = PlatformDbFixture.Strong, newPassword = "Brand-New-Strong-Pw-7!" });
        await ProblemAsync(r, HttpStatusCode.BadRequest, "VALIDATION_FAILED"); // the right password is not even checked while locked
    }

    // ---------- secrets ----------

    [Fact]
    public async Task Passwords_hashes_and_stamps_never_appear_in_any_response_or_log_entry()
    {
        const string wrong = "Wrong-Secret-Pw-91827!";
        const string next = "Next-Secret-Pw-55731!";
        var name = await _fx.NewAgentAsync(password: "First-Secret-Pw-33114!");
        var c = _factory.NewClient();
        var bodies = new List<string>();
        async Task<HttpResponseMessage> Keep(Task<HttpResponseMessage> t)
        {
            var r = await t;
            bodies.Add(await r.Content.ReadAsStringAsync(Ct) + string.Join(";", r.Headers.Select(h => h.Key + "=" + string.Join(",", h.Value)).Where(h => !h.StartsWith("Set-Cookie", StringComparison.Ordinal))));
            return r;
        }

        await Keep(c.CsrfAsync());
        await Keep(c.LoginAsync(name, wrong));
        await Keep(c.LoginAsync(name, "First-Secret-Pw-33114!"));
        await Keep(c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = wrong, newPassword = next }));
        await Keep(c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = "First-Secret-Pw-33114!", newPassword = "short" }));
        await Keep(c.SendAsync(HttpMethod.Post, Auth + "/password", new { currentPassword = "First-Secret-Pw-33114!", newPassword = next }));
        await Keep(c.MeAsync());
        await Keep(c.SendAsync(HttpMethod.Post, Auth + "/logout"));

        var user = await _fx.UserAsync(name);
        var everything = string.Join("\n", bodies) + "\n" + _logs.All;
        foreach (var secret in new[] { wrong, next, "First-Secret-Pw-33114!", user.PasswordHash, user.SecurityStamp })
        {
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_login_bucket_is_rate_limited_per_address_with_retry_after_before_any_other_check()
    {
        await using var limited = new PlatformFactory(_fx.Db.ConnectionString, _fx.Time, settings: new() { ["PlatformRateLimiting:PermitLimit"] = "3", ["PlatformRateLimiting:WindowSeconds"] = "600" });
        var c = limited.NewClient();
        await c.CsrfAsync();
        for (var i = 0; i < 3; i++)
        {
            await ProblemAsync(await c.LoginAsync("nobody.here", "x"), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        }

        var refused = await c.LoginAsync("nobody.here", "x");
        await ProblemAsync(refused, HttpStatusCode.TooManyRequests, "RATE_LIMITED");
        Assert.InRange(int.Parse(refused.Headers.GetValues("Retry-After").Single()), 1, 600);
        await ProblemAsync(await c.SendAsync(HttpMethod.Post, Auth + "/login", xsrf: false), HttpStatusCode.TooManyRequests, "RATE_LIMITED"); // before CSRF and body
    }

    [Fact]
    public async Task The_data_protection_ring_is_the_platform_one_in_its_own_directory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ym-platform-dp-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var f = new PlatformFactory(_fx.Db.ConnectionString, _fx.Time, settings: new() { [PlatformConstants.KeysPathKey] = dir });
            var name = await _fx.NewAgentAsync();
            await f.NewClient().SignInAsync(name, PlatformDbFixture.Strong);
            var keys = Directory.GetFiles(dir, "key-*.xml");
            Assert.NotEmpty(keys);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
