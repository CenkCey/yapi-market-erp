using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.Platform.Api;
using YapiMarket.Platform.Infrastructure;
using static YapiMarket.IntegrationTests.UserTestKit;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-057 P3 S2: the company realm and the platform realm are closed to each other (own cookie, own antiforgery, own Data Protection ring, no bearer).
/// Both hosts run in-process against ONE throwaway database; each is called with the OTHER realm's credentials on every operation that matters.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class RealmIsolationTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string PlatformAuth = "/api/platform/v1/auth";
    private const string Password = "Very-Strong-Pw-2026!";

    private sealed class PlatformHostFactory(string connectionString) : WebApplicationFactory<PlatformApiMarker>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:YapiMarketPlatform", connectionString);
            builder.UseSetting("urls", "");
            builder.UseSetting(PlatformConstants.KeysPathKey, Path.Combine(Path.GetTempPath(), "ym-realm-keys-" + Guid.NewGuid().ToString("N")));
            builder.UseSetting("PlatformRateLimiting:PermitLimit", "100000");
            builder.UseSetting("PlatformRateLimiting:CsrfPermitLimit", "100000");
            builder.UseSetting("PlatformAuth:RequireMfa", "false");
        }
    }

    private static HttpClient Raw(WebApplicationFactory<PlatformApiMarker> f) =>
        f.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false, AllowAutoRedirect = false });

    private static HttpRequestMessage Request(HttpMethod method, string path, string? cookie = null, (string Name, string Value)? header = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (header is { } h) request.Headers.TryAddWithoutValidation(h.Name, h.Value);
        if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    private async Task<(string SessionCookie, string Xsrf, string UserName, string Paf)> PlatformSignInAsync(PlatformHostFactory platform)
    {
        var name = "agent" + Guid.NewGuid().ToString("N")[..12];
        await using (var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(fx.Db.ConnectionString).Options))
        {
            Assert.IsType<PlatformAdminResult.Created>(await PlatformAdminProvisioner.CreateAsync(db, name, "Ajan", Password, DateTimeOffset.UtcNow, ct: Ct));
            await db.PlatformUsers.Where(u => u.UserName == name).ExecuteUpdateAsync(u => u.SetProperty(x => x.MustChangePassword, false), Ct);
        }

        var client = Raw(platform);
        var csrf = await client.SendAsync(Request(HttpMethod.Get, PlatformAuth + "/csrf"), Ct);
        var anonymousXsrf = ApiFixture.SetCookieValue(csrf, "__Host-XSRF-PLATFORM")!;
        var pafCookie = ApiFixture.SetCookieValue(csrf, "__Host-ym_paf")!;
        var login = await client.SendAsync(Request(HttpMethod.Post, PlatformAuth + "/login", $"__Host-ym_paf={pafCookie}", ("X-XSRF-PLATFORM", anonymousXsrf), new { userName = name, password = Password }), Ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return (ApiFixture.SetCookieValue(login, "__Host-ym_platform")!, ApiFixture.SetCookieValue(login, "__Host-XSRF-PLATFORM")!, name, pafCookie);
    }

    [Fact]
    public async Task Company_cookies_tokens_and_bearer_are_rejected_on_every_platform_operation()
    {
        await using var platform = new PlatformHostFactory(fx.Db.ConnectionString);
        var user = await fx.CreateUserAsync([YapiMarket.Application.Auth.AuthRoles.Manager]);
        var web = await fx.SignInWebAsync(user);
        var mobile = await fx.SignInMobileAsync(user);
        var companyCookies = $"__Host-ym_session={web.SessionCookie}; __Host-XSRF-TOKEN={web.Xsrf}";
        var client = Raw(platform);

        // authenticated platform operations: 401 with every company credential, whatever the CSRF material
        foreach (var (method, path) in new[] { (HttpMethod.Get, "/me"), (HttpMethod.Post, "/logout"), (HttpMethod.Post, "/password") })
        {
            foreach (var request in new[]
                     {
                         Request(method, PlatformAuth + path, companyCookies, ("X-XSRF-TOKEN", web.Xsrf)),
                         Request(method, PlatformAuth + path, companyCookies, ("X-XSRF-PLATFORM", web.Xsrf)),
                         Request(method, PlatformAuth + path, null, ("Authorization", "Bearer " + mobile.AccessToken)),
                         Request(method, PlatformAuth + path, $"__Host-ym_platform={web.SessionCookie}"), // the company ticket under the platform cookie name
                     })
            {
                await PlatformProblemAsync(await client.SendAsync(request, Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
            }
        }

        // anonymous platform operations: the company antiforgery material does not satisfy the platform check, and credentials of one realm never log in to the other
        var loginBody = new { userName = user.UserName, password = user.Password };
        await PlatformProblemAsync(await client.SendAsync(Request(HttpMethod.Post, PlatformAuth + "/login", companyCookies, ("X-XSRF-TOKEN", web.Xsrf), loginBody), Ct), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        var csrf = await client.SendAsync(Request(HttpMethod.Get, PlatformAuth + "/csrf", companyCookies, ("Authorization", "Bearer " + mobile.AccessToken)), Ct);
        Assert.Equal(HttpStatusCode.NoContent, csrf.StatusCode);
        Assert.Null(ApiFixture.SetCookieValue(csrf, "__Host-XSRF-TOKEN")); // the company token cookie is never issued here
        var paf = ApiFixture.SetCookieValue(csrf, "__Host-ym_paf")!;
        var xsrf = ApiFixture.SetCookieValue(csrf, "__Host-XSRF-PLATFORM")!;
        await PlatformProblemAsync(await client.SendAsync(Request(HttpMethod.Post, PlatformAuth + "/login", $"__Host-ym_paf={paf}", ("X-XSRF-PLATFORM", xsrf), loginBody), Ct), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");

        // nothing under the company API prefix exists on the platform host
        await PlatformProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/api/v1/auth/me", companyCookies), Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task A_platform_cookie_and_token_are_rejected_on_the_company_api_and_a_company_login_cannot_use_a_platform_admin()
    {
        await using var platform = new PlatformHostFactory(fx.Db.ConnectionString);
        var (cookie, xsrf, agent, _) = await PlatformSignInAsync(platform);
        var platformCookies = $"__Host-ym_platform={cookie}; __Host-XSRF-PLATFORM={xsrf}";
        var company = ApiFixture.NewClient(fx.Factory, handleCookies: false);

        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "/api/v1/auth/me"), (HttpMethod.Post, "/api/v1/auth/logout"), (HttpMethod.Post, "/api/v1/auth/password"),
                     (HttpMethod.Get, "/api/v1/users"), (HttpMethod.Get, "/api/v1/support-requests"), (HttpMethod.Post, "/api/v1/support-requests"),
                     (HttpMethod.Get, "/api/v1/support-actions"), (HttpMethod.Get, "/api/v1/audit-events"),
                 })
        {
            foreach (var request in new[]
                     {
                         Request(method, path, platformCookies, ("X-XSRF-PLATFORM", xsrf)),
                         Request(method, path, platformCookies, ("X-XSRF-TOKEN", xsrf)),
                         Request(method, path, $"__Host-ym_session={cookie}; __Host-XSRF-TOKEN={xsrf}", ("X-XSRF-TOKEN", xsrf)), // the platform ticket under the company cookie name
                     })
            {
                await ProblemAssert.ProblemAsync(await company.SendAsync(request, Ct), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
            }
        }

        // a platform user name is not a company user and the other way round
        var companyClient = ApiFixture.NewClient(fx.Factory);
        var token = await ApiFixture.FetchXsrfAsync(companyClient);
        var login = Request(HttpMethod.Post, "/api/v1/auth/login", null, ("X-XSRF-TOKEN", token), new { userName = agent, password = Password });
        await ProblemAssert.ProblemAsync(await companyClient.SendAsync(login, Ct), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
    }

    [Fact]
    public async Task A_valid_platform_session_with_a_company_csrf_token_is_refused_on_every_platform_unsafe_operation()
    {
        await using var platform = new PlatformHostFactory(fx.Db.ConnectionString);
        var (cookie, xsrf, _, paf) = await PlatformSignInAsync(platform);
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([YapiMarket.Application.Auth.AuthRoles.Manager]));
        var session = $"__Host-ym_platform={cookie}; __Host-ym_paf={paf}; __Host-XSRF-PLATFORM={xsrf}";
        var client = Raw(platform);

        foreach (var path in new[] { "/logout", "/password" })
        {
            foreach (var header in new[] { ("X-XSRF-TOKEN", web.Xsrf), ("X-XSRF-PLATFORM", web.Xsrf) }) // the company token under its own and under the platform header name
            {
                await PlatformProblemAsync(await client.SendAsync(Request(HttpMethod.Post, PlatformAuth + path, session, header, new { currentPassword = Password, newPassword = "Another-Strong-Pw-1!" }), Ct), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
            }
        }

        // login CSRF: a fresh anonymous platform pair is needed, a company token does not satisfy it
        var csrf = await client.SendAsync(Request(HttpMethod.Get, PlatformAuth + "/csrf"), Ct);
        var anonymousPaf = $"__Host-ym_paf={ApiFixture.SetCookieValue(csrf, "__Host-ym_paf")}";
        foreach (var header in new[] { ("X-XSRF-TOKEN", web.Xsrf), ("X-XSRF-PLATFORM", web.Xsrf) })
        {
            await PlatformProblemAsync(await client.SendAsync(Request(HttpMethod.Post, PlatformAuth + "/login", anonymousPaf, header, new { userName = "x", password = "y" }), Ct), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        }

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Get, PlatformAuth + "/me", session), Ct)).StatusCode); // the session itself is fine, nothing was done
    }

    [Fact]
    public async Task A_valid_company_session_with_a_platform_csrf_token_is_refused_on_the_company_unsafe_routes()
    {
        await using var platform = new PlatformHostFactory(fx.Db.ConnectionString);
        var (_, platformXsrf, _, _) = await PlatformSignInAsync(platform);
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([YapiMarket.Application.Auth.AuthRoles.Manager]));
        var id = Guid.NewGuid();
        var routes = new (HttpMethod Method, string Path)[]
        {
            (HttpMethod.Post, "/api/v1/auth/logout"), (HttpMethod.Post, "/api/v1/auth/password"), (HttpMethod.Post, "/api/v1/users"), (HttpMethod.Put, $"/api/v1/users/{id:D}/roles"),
            (HttpMethod.Post, "/api/v1/support-requests"), (HttpMethod.Post, $"/api/v1/support-requests/{id:D}/messages"), (HttpMethod.Post, $"/api/v1/support-requests/{id:D}/close"),
        };
        foreach (var (method, path) in routes)
        {
            foreach (var header in new[] { ("X-XSRF-PLATFORM", platformXsrf), ("X-XSRF-TOKEN", platformXsrf) }) // the platform token under its own and under the company header name
            {
                var request = Request(method, path, null, header, new { });
                request.Headers.TryAddWithoutValidation("If-Match", "\"AAAAAAAAB9E=\"");
                await ProblemAssert.ProblemAsync(await web.Client.SendAsync(request, Ct), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID"); // the company session cookie and its own antiforgery cookie ride along from the jar
            }
        }

        // company login CSRF: a fresh company token pair is needed, a platform token does not satisfy it
        var anonymous = ApiFixture.NewClient(fx.Factory);
        await ApiFixture.FetchXsrfAsync(anonymous);
        await ProblemAssert.ProblemAsync(await anonymous.SendAsync(Request(HttpMethod.Post, "/api/v1/auth/login", null, ("X-XSRF-TOKEN", platformXsrf), new { userName = "x", password = "y" }), Ct), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
    }

    [Fact]
    public async Task Both_realms_work_side_by_side_in_one_cookie_jar_without_touching_each_other()
    {
        await using var platform = new PlatformHostFactory(fx.Db.ConnectionString);
        var (cookie, xsrf, _, _) = await PlatformSignInAsync(platform);
        var user = await fx.CreateUserAsync([YapiMarket.Application.Auth.AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);
        var both = $"__Host-ym_platform={cookie}; __Host-XSRF-PLATFORM={xsrf}; __Host-ym_session={web.SessionCookie}; __Host-XSRF-TOKEN={web.Xsrf}";

        var p = await Raw(platform).SendAsync(Request(HttpMethod.Get, PlatformAuth + "/me", both), Ct);
        Assert.Equal(HttpStatusCode.OK, p.StatusCode);
        Assert.StartsWith("agent", (await ApiFixture.JsonAsync(p)).RootElement.GetProperty("userName").GetString());
        var c = await ApiFixture.NewClient(fx.Factory, handleCookies: false).SendAsync(Request(HttpMethod.Get, "/api/v1/auth/me", both), Ct);
        Assert.Equal(HttpStatusCode.OK, c.StatusCode);
        Assert.Equal(user.UserName, (await ApiFixture.JsonAsync(c)).RootElement.GetProperty("userName").GetString());
    }

    private static async Task PlatformProblemAsync(HttpResponseMessage r, HttpStatusCode status, string code)
    {
        Assert.Equal(status, r.StatusCode);
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        var json = (await ApiFixture.JsonAsync(r)).RootElement;
        Assert.Equal(code, json.GetProperty("code").GetString());
        Assert.StartsWith("urn:yapimarket:platform-problem:", json.GetProperty("type").GetString());
    }

    private UserTestKit _k => new(fx);
}
