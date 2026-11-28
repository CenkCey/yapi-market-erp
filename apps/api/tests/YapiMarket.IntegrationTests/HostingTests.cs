using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;

namespace YapiMarket.IntegrationTests;

// Rate limiting (T1), CORS (T15), HSTS/HTTPS (T14), Data Protection, startup checks (ADR-011) and the ApiFactory-level behaviour.
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class HostingTests(ApiFixture fx)
{
    private const string GoodToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    // ---------- rate limiting ----------

    private ApiFactory LimitedFactory(int permit = 3) => new(fx, "Production")
    {
        Settings = new()
        {
            ["RateLimiting:Auth:PermitLimit"] = permit.ToString(),
            ["RateLimiting:Auth:CsrfPermitLimit"] = permit.ToString(),
            ["RateLimiting:Auth:WindowSeconds"] = "60",
        },
    };

    private static async Task AssertRateLimitedAsync(HttpResponseMessage response)
    {
        await ProblemAssert.ProblemAsync(response, HttpStatusCode.TooManyRequests, "RATE_LIMITED");
        var retryAfter = Assert.Single(response.Headers.GetValues("Retry-After"));
        Assert.True(int.TryParse(retryAfter, out var seconds) && seconds is >= 1 and <= 60, "Retry-After: " + retryAfter);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task The_fourth_request_per_minute_to_each_of_the_five_operations_is_429_with_retry_after_T1()
    {
        await using var factory = LimitedFactory();
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var client = ApiFixture.NewClient(factory);
        // Every operation uses its own address: login and issueToken share one per-IP credential bucket (F6), so they cannot be probed from one IP in this test.

        var calls = new (string Name, Func<Task<HttpResponseMessage>> Call)[]
        {
            ("getCsrfToken", () => Send(HttpMethod.Get, AuthHttp.Csrf, "192.0.2.10")),
            ("login", () => client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = "x" }, xsrf: "bad", remoteIp: "192.0.2.11")),
            ("issueToken", () => client.PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = "x" }, remoteIp: "192.0.2.12")),
            ("refreshToken", () => client.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = GoodToken }, remoteIp: "192.0.2.13")),
            ("revokeToken", () => client.PostJsonAsync(AuthHttp.Revoke, new { refreshToken = GoodToken }, remoteIp: "192.0.2.14")),
        };

        Task<HttpResponseMessage> Send(HttpMethod method, string path, string ip)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.TryAddWithoutValidation(TestRemoteAddressStartupFilter.Header, ip);
            return client.SendAsync(request);
        }

        foreach (var (name, call) in calls)
        {
            for (var i = 1; i <= 3; i++)
            {
                var response = await call();
                Assert.True(response.StatusCode != HttpStatusCode.TooManyRequests, $"{name} request {i} was throttled");
            }

            await AssertRateLimitedAsync(await call());
        }
    }

    [Fact]
    public async Task Rate_limiting_runs_before_csrf_media_type_and_body_checks()
    {
        await using var factory = LimitedFactory(permit: 2);
        var client = ApiFixture.NewClient(factory);
        const string Ip = "192.0.2.20";
        for (var i = 0; i < 2; i++)
        {
            await client.PostRawAsync(AuthHttp.Login, "not json", "text/plain", xsrf: null, remoteIp: Ip);
        }

        // Without limiting this would be 403 CSRF (login), 415, or 400: the limiter answers first.
        await AssertRateLimitedAsync(await client.PostRawAsync(AuthHttp.Login, "not json", "text/plain", xsrf: null, remoteIp: Ip));
    }

    [Fact]
    public async Task Partitions_are_per_ip_and_per_route_and_other_operations_are_never_throttled()
    {
        await using var factory = LimitedFactory(permit: 2);
        var client = ApiFixture.NewClient(factory);
        for (var i = 0; i < 2; i++) await client.PostJsonAsync(AuthHttp.Tokens, new { userName = "x", password = "y" }, remoteIp: "192.0.2.31");
        await AssertRateLimitedAsync(await client.PostJsonAsync(AuthHttp.Tokens, new { userName = "x", password = "y" }, remoteIp: "192.0.2.31"));

        // another address, same route: own window
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.PostJsonAsync(AuthHttp.Tokens, new { userName = "x", password = "y" }, remoteIp: "192.0.2.32")).StatusCode);
        // same address, another limited route: own window
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = GoodToken }, remoteIp: "192.0.2.31")).StatusCode);

        // me, logout, catalog and unknown routes are not limited (contract: 429 exactly on the five operations).
        var session = await fx.SignInMobileAsync(await fx.CreateUserAsync([AuthRoles.Shelf]), factory);
        var bearer = AuthHttp.BearerClient(factory, session.AccessToken);
        for (var i = 0; i < 12; i++)
        {
            foreach (var path in new[] { AuthHttp.Me, "/api/v1/units", "/api/v1/variants", "/api/v1/nope" })
            {
                Assert.NotEqual(HttpStatusCode.TooManyRequests, (await bearer.GetAsync(path)).StatusCode);
            }

            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await bearer.PostAsync(AuthHttp.Logout, null)).StatusCode);
        }
    }

    [Fact]
    public async Task Eleventh_issue_token_attempt_in_a_minute_from_one_ip_is_429_with_the_default_limit_of_10()
    {
        var defaults = new ApiFactory(fx, "Production")
        {
            Settings = new() { ["RateLimiting:Auth:PermitLimit"] = "10", ["RateLimiting:Auth:WindowSeconds"] = "60" },
        };
        await using var _ = defaults;
        var client = ApiFixture.NewClient(defaults);
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 11; i++)
        {
            statuses.Add((await client.PostJsonAsync(AuthHttp.Tokens, new { userName = "nobody", password = "x" }, remoteIp: "192.0.2.50")).StatusCode);
        }

        Assert.Equal(10, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]); // the 11th within the window
    }

    // ---------- CORS (T15) ----------

    private static HttpRequestMessage Preflight(string path, string origin, string method = "POST", string headers = "authorization,content-type")
    {
        var request = new HttpRequestMessage(HttpMethod.Options, path);
        request.Headers.TryAddWithoutValidation("Origin", origin);
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", method);
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", headers);
        return request;
    }

    [Theory]
    [InlineData("capacitor://localhost")]
    [InlineData("https://localhost")]
    public async Task Preflight_from_a_listed_mobile_origin_is_answered_without_authentication_and_without_credentials(string origin)
    {
        foreach (var path in new[] { AuthHttp.Tokens, AuthHttp.Refresh, "/api/v1/units", AuthHttp.Me })
        {
            var response = await fx.Anonymous().SendAsync(Preflight(path, origin));

            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode); // never 401
            Assert.Equal(origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
            Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
            var allowedHeaders = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers"));
            Assert.Contains("authorization", allowedHeaders, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("content-type", allowedHeaders, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("*", string.Join(",", response.Headers.GetValues("Access-Control-Allow-Origin")));
        }
    }

    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://localhost:8100")]   // dev live-reload origin: Development only
    [InlineData("capacitor://localhost.evil.example")]
    [InlineData("null")]
    public async Task Preflight_from_other_origins_gets_no_cors_headers_and_is_not_a_401(string origin)
    {
        var response = await fx.Anonymous().SendAsync(Preflight(AuthHttp.Tokens, origin));

        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Headers"));
    }

    [Fact]
    public async Task Preflight_requesting_an_unlisted_header_or_method_is_not_granted()
    {
        var header = await fx.Anonymous().SendAsync(Preflight(AuthHttp.Tokens, "capacitor://localhost", headers: "authorization,x-evil"));
        Assert.False(header.Headers.Contains("Access-Control-Allow-Origin") && header.Headers.Contains("Access-Control-Allow-Headers")
                     && string.Join(",", header.Headers.GetValues("Access-Control-Allow-Headers")).Contains("x-evil", StringComparison.OrdinalIgnoreCase));

        var method = await fx.Anonymous().SendAsync(Preflight(AuthHttp.Tokens, "capacitor://localhost", method: "TRACE"));
        Assert.False(method.Headers.Contains("Access-Control-Allow-Methods") && string.Join(",", method.Headers.GetValues("Access-Control-Allow-Methods")).Contains("TRACE"));
    }

    [Fact]
    public async Task Actual_requests_from_an_allowed_origin_expose_the_documented_headers_and_never_allow_credentials()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/units");
        request.Headers.TryAddWithoutValidation("Origin", "capacitor://localhost");
        var response = await fx.Anonymous().SendAsync(request);

        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Equal("capacitor://localhost", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        var exposed = string.Join(",", response.Headers.GetValues("Access-Control-Expose-Headers"));
        Assert.Contains("WWW-Authenticate", exposed);
        Assert.Contains("Retry-After", exposed);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));

        var evil = new HttpRequestMessage(HttpMethod.Get, "/api/v1/units");
        evil.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
        Assert.False((await fx.Anonymous().SendAsync(evil)).Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Development_adds_the_live_reload_origin_from_configuration_only_in_development()
    {
        var response = await ApiFixture.NewClient(fx.DevFactory).SendAsync(Preflight(AuthHttp.Tokens, "http://localhost:8100"));
        Assert.Equal("http://localhost:8100", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("https://*.example.com")]
    [InlineData("https://host/path")]
    [InlineData("https://host/")]
    [InlineData("not a url")]
    public void Wildcard_or_malformed_cors_origins_fail_startup(string origin)
    {
        using var factory = new ApiFactory(fx, "Production") { Settings = new() { ["Cors:MobileOrigins:0"] = origin } };
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("Cors:MobileOrigins", ex.ToString());
    }

    [Fact]
    public async Task The_web_origin_gets_no_cors_headers_because_the_web_client_is_same_origin()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/units");
        request.Headers.TryAddWithoutValidation("Origin", "https://localhost:4200");
        Assert.False((await fx.Anonymous().SendAsync(request)).Headers.Contains("Access-Control-Allow-Origin"));
        await Task.CompletedTask;
    }

    // ---------- HSTS / HTTPS (T14) ----------

    [Fact]
    public async Task Hsts_header_is_sent_outside_development_but_not_in_development()
    {
        foreach (var (factory, expected) in new[] { (fx.Factory, true), (fx.DevFactory, false) })
        {
            var client = ApiFixture.NewClient(factory);
            client.BaseAddress = new Uri("https://api.yapimarket.test"); // HSTS never applies to localhost
            var response = await client.GetAsync("/api/v1/units");
            Assert.Equal(expected, response.Headers.Contains("Strict-Transport-Security"));
            if (expected)
            {
                var value = response.Headers.GetValues("Strict-Transport-Security").Single();
                Assert.Contains("max-age=", value);
                Assert.DoesNotContain("preload", value);
                Assert.DoesNotContain("includeSubDomains", value);
            }
        }
    }

    [Fact]
    public async Task There_is_no_http_to_https_redirect_middleware()
    {
        var client = ApiFixture.NewClient(fx.Factory);
        client.BaseAddress = new Uri("http://localhost");
        var response = await client.GetAsync("/api/v1/units");
        Assert.False((int)response.StatusCode is >= 300 and < 400);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public void Kestrel_is_configured_for_https_endpoints_only()
    {
        // Reads the shipped appsettings.json on its own, so the result does not depend on ASPNETCORE_URLS or other machine settings.
        var contentRoot = fx.Factory.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostEnvironment>().ContentRootPath;
        var configuration = new ConfigurationBuilder().AddJsonFile(Path.Combine(contentRoot, "appsettings.json"), optional: false).Build();

        var endpoints = configuration.GetSection("Kestrel:Endpoints").GetChildren().ToList();
        Assert.NotEmpty(endpoints);
        Assert.All(endpoints, e => Assert.StartsWith("https://", e["Url"]));
        Assert.Null(configuration["urls"]);
        Assert.Null(HttpsOnlyGuard.Validate(configuration));
    }

    // ---------- Data Protection ----------

    [Fact]
    public async Task Data_protection_keys_are_persisted_to_the_configured_directory()
    {
        await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));

        Assert.True(Directory.Exists(fx.KeyRingDirectory));
        Assert.NotEmpty(Directory.GetFiles(fx.KeyRingDirectory, "key-*.xml"));
    }

    [Fact]
    public void Data_protection_application_name_is_fixed()
    {
        var options = fx.Factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.DataProtection.DataProtectionOptions>>();
        Assert.Equal("YapiMarket", options.Value.ApplicationDiscriminator);
    }

    [Fact]
    public void A_missing_key_ring_path_outside_development_fails_startup()
    {
        using var factory = new ApiFactory(fx, "Production") { Settings = new() { ["DataProtection:KeysPath"] = "" } };
        Assert.Contains("DataProtection:KeysPath", Assert.ThrowsAny<Exception>(() => factory.CreateClient()).ToString());
    }

    [Fact]
    public async Task Development_may_use_the_default_key_ring()
    {
        using var factory = new ApiFactory(fx, "Development") { Settings = new() { ["DataProtection:KeysPath"] = "" } };
        using var client = ApiFixture.NewClient(factory);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(AuthHttp.Csrf)).StatusCode);
        await Task.CompletedTask;
    }

    // ---------- startup checks (ADR-011) ----------

    [Fact]
    public async Task Startup_fails_fast_and_logs_critical_when_read_committed_snapshot_is_off()
    {
        await using var plain = await LocalDbTestDatabase.CreateEmptyAsync(); // plain CREATE DATABASE: RCSI OFF, no tables
        await using (var verify = plain.CreateContext())
        {
            Assert.False(await DatabaseSettingsCheck.IsReadCommittedSnapshotOnAsync(verify));
        }

        var logs = new CapturingLoggerProvider();
        using var factory = new ApiFactory(fx, "Production") { ConnectionString = plain.ConnectionString, Logs = logs };

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("READ_COMMITTED_SNAPSHOT", ex.ToString());
        Assert.Contains(logs.Entries, e => e.StartsWith("Critical", StringComparison.Ordinal) && e.Contains("READ_COMMITTED_SNAPSHOT"));
    }

    [Fact]
    public async Task Startup_passes_on_a_migrated_database_with_rcsi_on()
    {
        await using var verify = fx.Db.CreateContext();
        Assert.True(await DatabaseSettingsCheck.IsReadCommittedSnapshotOnAsync(verify));

        var logs = new CapturingLoggerProvider();
        using var factory = new ApiFactory(fx, "Production") { Logs = logs };
        using var client = ApiFixture.NewClient(factory);
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(AuthHttp.Csrf)).StatusCode);
        Assert.DoesNotContain(logs.Entries, e => e.StartsWith("Critical", StringComparison.Ordinal));
    }

    [Fact]
    public void Startup_fails_when_an_auth_port_cannot_be_resolved()
    {
        using var factory = new ApiFactory(fx, "Production")
        {
            ExtraServices = s =>
            {
                var lockout = s.Where(d => d.ServiceType == typeof(AuthLockoutOptions)).ToList();
                foreach (var d in lockout) s.Remove(d);
            },
        };

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("AuthLockoutOptions", ex.ToString());
    }

    [Fact]
    public void Invalid_session_or_lockout_options_fail_startup()
    {
        foreach (var settings in new[]
                 {
                     new Dictionary<string, string?> { ["Auth:Sessions:WebAbsoluteLifetime"] = "01:00:00" },       // < idle
                     new Dictionary<string, string?> { ["Auth:Lockout:MaxFailedAttempts"] = "0" },
                     new Dictionary<string, string?> { ["Auth:PasswordHashing:IterationCount"] = "5" },
                 })
        {
            using var factory = new ApiFactory(fx, "Production") { Settings = settings };
            Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        }
    }

    [Fact]
    public void Configured_lifetimes_are_bound_from_configuration()
    {
        using var factory = new ApiFactory(fx, "Production") { Settings = new() { ["Auth:Sessions:AccessTokenLifetime"] = "00:05:00" } };
        var options = factory.Services.GetRequiredService<AuthSessionOptions>();
        Assert.Equal(TimeSpan.FromMinutes(5), options.AccessTokenLifetime);
        Assert.Equal(TimeSpan.FromHours(8), options.WebIdleLifetime);
        Assert.Equal(TimeSpan.FromDays(30), options.MobileAbsoluteLifetime);
        Assert.Equal(5, factory.Services.GetRequiredService<AuthLockoutOptions>().MaxFailedAttempts);
    }

}
