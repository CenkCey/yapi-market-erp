using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

// ERP-009 P4 fix round: HTTPS-only guard (L1), CSRF/rate-limit security events (Q1), forwarded headers (Q2), CSRF branches (Q3), antiforgery cookie (Q16).
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class P4FixesTests(ApiFixture fx)
{
    private const string GoodToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    // ---------- L1: HTTPS-only guard ----------

    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value)).Build();

    [Fact]
    public void Guard_accepts_https_only_configuration()
    {
        Assert.Null(HttpsOnlyGuard.Validate(Config(("Kestrel:Endpoints:Https:Url", "https://localhost:5001"))));
        Assert.Null(HttpsOnlyGuard.Validate(Config(("Kestrel:Endpoints:Https:Url", "https://localhost:5001"), ("Kestrel:Endpoints:Other:Url", "HTTPS://*:6001"))));
        Assert.Null(HttpsOnlyGuard.Validate(Config(("urls", "https://localhost:5001;https://localhost:5002")))); // https urls are a valid binding too
        Assert.Null(HttpsOnlyGuard.Validate(Config(("Kestrel:Endpoints:Https:Url", "https://localhost:5001"), ("Kestrel:Endpoints:Unused:Url", ""))));
    }

    [Fact]
    public void Guard_rejects_missing_or_plain_http_configuration_naming_only_keys()
    {
        var cases = new (string Name, IConfiguration Config)[]
        {
            ("nothing configured (wrong content root)", Config()),
            ("empty endpoint url", Config(("Kestrel:Endpoints:Https:Url", ""))),
            ("http endpoint", Config(("Kestrel:Endpoints:Http:Url", "http://localhost:5000"))),
            ("https plus http endpoint", Config(("Kestrel:Endpoints:Https:Url", "https://localhost:5001"), ("Kestrel:Endpoints:Http:Url", "http://localhost:5000"))),
            ("urls http", Config(("Kestrel:Endpoints:Https:Url", "https://localhost:5001"), ("urls", "http://localhost:5000"))),
            ("urls mixed", Config(("urls", "https://localhost:5001;http://localhost:5000"))),
            ("urls wildcard http", Config(("urls", "http://+:80"))),
            ("http ports", Config(("Kestrel:Endpoints:Https:Url", "https://localhost:5001"), ("HTTP_PORTS", "8080"))),
        };

        foreach (var (name, config) in cases)
        {
            var error = HttpsOnlyGuard.Validate(config);
            Assert.True(error is not null, name);
            Assert.DoesNotContain("localhost:5000", error); // never echoes configured addresses
            Assert.Matches("Kestrel|urls|HTTP_PORTS", error!);
        }
    }

    [Fact]
    public void Guard_with_no_endpoint_explains_the_content_root_cause()
    {
        var error = HttpsOnlyGuard.Validate(Config());
        Assert.Contains("Kestrel:Endpoints:Https:Url", error);
        Assert.Contains("content root", error);
    }

    [Theory]
    [InlineData("Kestrel:Endpoints:Https:Url", "")]
    [InlineData("Kestrel:Endpoints:Http:Url", "http://localhost:5000")]
    [InlineData("urls", "http://localhost:5000")]
    public void Host_start_fails_before_listening_when_the_configuration_is_not_https_only(string key, string value)
    {
        using var factory = new ApiFactory(fx, "Production") { Settings = new() { [key] = value } };

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("HTTPS-only startup guard failed", ex.ToString());
        Assert.DoesNotContain("localhost:5000", ex.ToString());
    }

    [Fact]
    public void Development_is_guarded_too()
    {
        using var factory = new ApiFactory(fx, "Development") { Settings = new() { ["urls"] = "http://localhost:5000" } };
        Assert.Contains("HTTPS-only startup guard failed", Assert.ThrowsAny<Exception>(() => factory.CreateClient()).ToString());
    }

    [Fact]
    public async Task Normal_https_configuration_starts()
    {
        await using var factory = new ApiFactory(fx, "Production");
        using var client = ApiFixture.NewClient(factory);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(AuthHttp.Csrf)).StatusCode);
    }

    private sealed class FakeServer(params string[] addresses) : IServer
    {
        public IFeatureCollection Features { get; } = Build(addresses);

        private static FeatureCollection Build(string[] addresses)
        {
            var features = new FeatureCollection();
            var feature = new ServerAddressesFeature();
            foreach (var a in addresses) feature.Addresses.Add(a);
            features.Set<IServerAddressesFeature>(feature);
            return features;
        }

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken) where TContext : notnull => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task After_start_any_non_https_bound_address_is_critical_and_fails_startup()
    {
        var logs = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        var config = Config(("Kestrel:Endpoints:Https:Url", "https://localhost:5001"));

        var bad = new HttpsOnlyGuard(config, new FakeServer("https://localhost:5001", "http://localhost:5000"), loggerFactory.CreateLogger<HttpsOnlyGuard>());
        await Assert.ThrowsAsync<InvalidOperationException>(() => bad.StartedAsync(CancellationToken.None));
        Assert.Contains(logs.Entries, e => e.StartsWith("Critical", StringComparison.Ordinal));

        var good = new HttpsOnlyGuard(config, new FakeServer("https://localhost:5001"), loggerFactory.CreateLogger<HttpsOnlyGuard>());
        await good.StartedAsync(CancellationToken.None);
        var none = new HttpsOnlyGuard(config, new FakeServer(), loggerFactory.CreateLogger<HttpsOnlyGuard>());
        await none.StartedAsync(CancellationToken.None);
    }

    // ---------- Q1: security events for CSRF and rate-limit rejections ----------

    private static int Count(CapturingLoggerProvider logs, string type) => logs.Entries.Count(e => e.Contains("Security event " + type));

    [Fact]
    public async Task Csrf_rejection_writes_exactly_one_security_event_with_session_reference_ip_and_operation()
    {
        var logs = new CapturingLoggerProvider();
        await using var factory = new ApiFactory(fx, "Production") { Logs = logs };
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user, factory);
        var sid = (await AuthHttp.SessionsOfAsync(fx, user.Id)).Single().Id;

        var request = new HttpRequestMessage(HttpMethod.Post, AuthHttp.Logout);
        request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", "forged-value-" + Guid.NewGuid().ToString("N"));
        request.Headers.TryAddWithoutValidation(TestRemoteAddressStartupFilter.Header, "203.0.113.31");
        await ProblemAssert.ProblemAsync(await web.Client.SendAsync(request), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");

        var entry = Assert.Single(logs.Entries, e => e.Contains("Security event CsrfRejected"));
        Assert.Contains("session=" + SessionIdLogHash.Short(sid), entry);
        Assert.Contains("user=" + user.Id.ToString("D"), entry);
        Assert.Contains("channel=Web", entry);
        Assert.Contains("ip=203.0.113.31", entry);
        Assert.Contains("op=Logout", entry);
        Assert.DoesNotContain(sid.ToString("D"), entry);
        Assert.DoesNotContain("forged-value", entry);

        // Anonymous login CSRF: no session, operation Login.
        var anonymous = ApiFixture.NewClient(factory);
        await anonymous.PostJsonAsync(AuthHttp.Login, new { userName = "x", password = "y" }, xsrf: null, remoteIp: "203.0.113.32");
        var login = Assert.Single(logs.Entries, e => e.Contains("Security event CsrfRejected") && e.Contains("ip=203.0.113.32"));
        Assert.Contains("op=Login", login);
        Assert.Equal(2, Count(logs, "CsrfRejected"));
    }

    [Fact]
    public async Task Rate_limit_rejection_writes_exactly_one_security_event_per_rejected_request()
    {
        var logs = new CapturingLoggerProvider();
        await using var factory = new ApiFactory(fx, "Production")
        {
            Logs = logs,
            Settings = new() { ["RateLimiting:Auth:PermitLimit"] = "2", ["RateLimiting:Auth:WindowSeconds"] = "60" },
        };
        var client = ApiFixture.NewClient(factory);
        for (var i = 0; i < 2; i++) await client.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = GoodToken }, remoteIp: "203.0.113.41");
        Assert.Equal(0, Count(logs, "RateLimitRejected"));

        await ProblemAssert.ProblemAsync(
            await client.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = GoodToken }, remoteIp: "203.0.113.41"), HttpStatusCode.TooManyRequests, "RATE_LIMITED");

        var entry = Assert.Single(logs.Entries, e => e.Contains("Security event RateLimitRejected"));
        Assert.Contains("ip=203.0.113.41", entry);
        Assert.Contains("op=RefreshToken", entry);
        Assert.DoesNotContain(GoodToken, entry);

        await client.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = GoodToken }, remoteIp: "203.0.113.41");
        Assert.Equal(2, Count(logs, "RateLimitRejected"));
    }

    // ---------- Q2: forwarded headers are not trusted ----------

    [Fact]
    public async Task X_forwarded_for_does_not_create_rate_limit_buckets_and_is_never_recorded_as_the_client_ip()
    {
        await using var factory = new ApiFactory(fx, "Production")
        {
            Settings = new() { ["RateLimiting:Auth:PermitLimit"] = "3", ["RateLimiting:Auth:WindowSeconds"] = "60" },
        };
        var client = ApiFixture.NewClient(factory);

        HttpRequestMessage Refresh(string forwarded)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, AuthHttp.Refresh) { Content = JsonContent(new { refreshToken = GoodToken }) };
            request.Headers.TryAddWithoutValidation(TestRemoteAddressStartupFilter.Header, "203.0.113.51");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwarded);
            request.Headers.TryAddWithoutValidation("X-Real-IP", forwarded);
            return request;
        }

        for (var i = 0; i < 3; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.SendAsync(Refresh($"198.51.100.{i + 1}"))).StatusCode);
        }

        await ProblemAssert.ProblemAsync(await client.SendAsync(Refresh("198.51.100.200")), HttpStatusCode.TooManyRequests, "RATE_LIMITED");

        // CreatedIp is the connection address, not the forwarded value.
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var issue = new HttpRequestMessage(HttpMethod.Post, AuthHttp.Tokens) { Content = JsonContent(new { userName = user.UserName, password = user.Password }) };
        issue.Headers.TryAddWithoutValidation(TestRemoteAddressStartupFilter.Header, "203.0.113.52");
        issue.Headers.TryAddWithoutValidation("X-Forwarded-For", "198.51.100.77, 10.0.0.1");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(issue)).StatusCode);
        Assert.Equal("203.0.113.52", Assert.Single(await AuthHttp.SessionsOfAsync(fx, user.Id)).CreatedIp);
    }

    private static StringContent JsonContent(object o) => new(System.Text.Json.JsonSerializer.Serialize(o), System.Text.Encoding.UTF8, "application/json");

    // ---------- Q3: CSRF branches ----------

    [Theory]
    [InlineData("DELETE")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    public async Task Other_unsafe_methods_with_a_cookie_session_need_the_xsrf_header(string method)
    {
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));

        foreach (var path in new[] { "/api/v1/units", "/api/v1/nope", AuthHttp.Me })
        {
            var response = await web.Client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        }

        // With a valid header the request passes CSRF and is answered by routing: 405 on a known GET route, 404 on an unknown one.
        var withHeader = new HttpRequestMessage(new HttpMethod(method), "/api/v1/units");
        withHeader.Headers.Add("X-XSRF-TOKEN", web.Xsrf);
        await ProblemAssert.ProblemAsync(await web.Client.SendAsync(withHeader), HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");
    }

    [Fact]
    public async Task Duplicate_xsrf_headers_are_rejected_even_when_both_are_valid()
    {
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        var request = new HttpRequestMessage(HttpMethod.Post, AuthHttp.Logout);
        request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", [web.Xsrf, web.Xsrf]);

        await ProblemAssert.ProblemAsync(await web.Client.SendAsync(request), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        Assert.Equal(HttpStatusCode.OK, (await web.Client.GetAsync(AuthHttp.Me)).StatusCode); // still signed in
    }

    [Fact]
    public async Task Valid_header_and_session_but_without_the_antiforgery_cookie_is_403()
    {
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        var client = AuthHttp.RawCookieClient(fx.Factory, web.SessionCookie, xsrfCookie: web.Xsrf); // session + readable token cookie, NO __Host-ym_af

        var response = await client.PostWithXsrfAsync(AuthHttp.Logout, web.Xsrf);

        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        Assert.Equal(HttpStatusCode.OK, (await AuthHttp.RawCookieClient(fx.Factory, web.SessionCookie).GetAsync(AuthHttp.Me)).StatusCode);
    }

    [Fact]
    public async Task Cookie_authenticated_post_to_a_get_only_route_is_403_csrf_before_permission_or_405()
    {
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        foreach (var path in new[] { "/api/v1/variants", "/api/v1/variants/1", "/api/v1/categories", AuthHttp.Me, AuthHttp.Csrf })
        {
            await ProblemAssert.ProblemAsync(await web.Client.PostWithXsrfAsync(path, null), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        }

        await ProblemAssert.ProblemAsync(await web.Client.PostWithXsrfAsync("/api/v1/variants", web.Xsrf), HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");

        // A roleless cookie user also gets the CSRF answer first (403 either way, but the code proves the order).
        var roleless = await fx.SignInWebAsync(await fx.CreateUserAsync([]));
        await ProblemAssert.ProblemAsync(await roleless.Client.PostWithXsrfAsync("/api/v1/variants", null), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
    }

    // ---------- Q16: antiforgery cookie token is kept or created ----------

    [Fact]
    public async Task Existing_antiforgery_cookie_token_is_kept_on_csrf_login_and_logout_and_created_when_missing()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var client = ApiFixture.NewClient(fx.Factory, handleCookies: false);

        // Missing: created.
        var first = await client.GetAsync(AuthHttp.Csrf);
        var af = ApiFixture.SetCookieValue(first, AuthConstants.AntiforgeryCookieName);
        var xsrf = ApiFixture.SetCookieValue(first, AuthConstants.XsrfCookieName)!;
        Assert.False(string.IsNullOrEmpty(af));

        // Present: kept (not re-sent), request token refreshed.
        var second = new HttpRequestMessage(HttpMethod.Get, AuthHttp.Csrf);
        second.Headers.TryAddWithoutValidation("Cookie", $"{AuthConstants.AntiforgeryCookieName}={af}");
        var secondResponse = await client.SendAsync(second);
        Assert.Null(ApiFixture.SetCookieLine(secondResponse, AuthConstants.AntiforgeryCookieName));
        Assert.NotNull(ApiFixture.SetCookieValue(secondResponse, AuthConstants.XsrfCookieName));

        // Login keeps it and re-binds the request token to the new identity.
        var login = new HttpRequestMessage(HttpMethod.Post, AuthHttp.Login) { Content = JsonContent(new { userName = user.UserName, password = user.Password }) };
        login.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", xsrf);
        login.Headers.TryAddWithoutValidation("Cookie", $"{AuthConstants.AntiforgeryCookieName}={af}");
        var loginResponse = await client.SendAsync(login);
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        Assert.Null(ApiFixture.SetCookieLine(loginResponse, AuthConstants.AntiforgeryCookieName));
        var session = ApiFixture.SetCookieValue(loginResponse, AuthConstants.CookieName)!;
        var boundXsrf = ApiFixture.SetCookieValue(loginResponse, AuthConstants.XsrfCookieName)!;
        Assert.NotEqual(xsrf, boundXsrf);

        // Logout keeps it as well and issues an anonymous request token.
        var logout = new HttpRequestMessage(HttpMethod.Post, AuthHttp.Logout);
        logout.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", boundXsrf);
        logout.Headers.TryAddWithoutValidation("Cookie", $"{AuthConstants.CookieName}={session}; {AuthConstants.AntiforgeryCookieName}={af}");
        var logoutResponse = await client.SendAsync(logout);
        Assert.Equal(HttpStatusCode.NoContent, logoutResponse.StatusCode);
        Assert.Null(ApiFixture.SetCookieLine(logoutResponse, AuthConstants.AntiforgeryCookieName));
        var anonymousXsrf = ApiFixture.SetCookieValue(logoutResponse, AuthConstants.XsrfCookieName)!;
        Assert.NotEqual(boundXsrf, anonymousXsrf);

        // The kept cookie token still validates the new anonymous request token (a second login works with it).
        var again = new HttpRequestMessage(HttpMethod.Post, AuthHttp.Login) { Content = JsonContent(new { userName = user.UserName, password = user.Password }) };
        again.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", anonymousXsrf);
        again.Headers.TryAddWithoutValidation("Cookie", $"{AuthConstants.AntiforgeryCookieName}={af}");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(again)).StatusCode);
    }
}
