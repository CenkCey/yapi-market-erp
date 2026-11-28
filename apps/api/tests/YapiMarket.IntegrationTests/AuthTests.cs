using System.Net;
using System.Net.Http.Headers;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class AuthTests(ApiFixture fx)
{
    [Theory]
    [InlineData("application/json")]
    [InlineData("text/html")]
    public async Task No_credentials_is_401_problem_json_never_a_redirect(string accept)
    {
        var client = fx.Anonymous();
        client.DefaultRequestHeaders.Accept.ParseAdd(accept);
        var response = await client.GetAsync("/api/v1/variants");

        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Equal("Bearer", string.Join(",", response.Headers.WwwAuthenticate.Select(h => h.ToString())));
    }

    [Fact]
    public async Task Garbage_bearer_is_401_invalid_token()
    {
        var client = fx.Anonymous();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not.a.jwt");
        var response = await client.GetAsync("/api/v1/variants");

        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Contains("invalid_token", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task Expired_and_wrongly_signed_tokens_are_401()
    {
        var s = await fx.SharedMobileAsync(AuthRoles.Shelf);
        foreach (var token in new[]
                 {
                     fx.ForgedToken(s.User.Id, s.SessionId, d => { d.NotBefore = DateTime.UtcNow.AddHours(-2); d.IssuedAt = DateTime.UtcNow.AddHours(-2); d.Expires = DateTime.UtcNow.AddMinutes(-5); }),
                     fx.ForgedToken(s.User.Id, s.SessionId, key: Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48))),
                 })
        {
            var client = fx.Anonymous();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await client.GetAsync("/api/v1/units");
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
            Assert.Contains("invalid_token", response.Headers.WwwAuthenticate.ToString());
        }
    }

    [Fact]
    public async Task Invalid_bearer_with_valid_cookie_is_401()
    {
        var client = await fx.ClientWithCookieAsync(AuthRoles.Manager);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/units")).StatusCode); // the cookie alone works

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "garbage");
        var response = await client.GetAsync("/api/v1/units");
        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Contains("invalid_token", response.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task Non_bearer_authorization_header_with_valid_cookie_is_401()
    {
        var client = await fx.ClientWithCookieAsync(AuthRoles.Manager);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", "dTpw");
        await ProblemAssert.ProblemAsync(await client.GetAsync("/api/v1/units"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Valid_bearer_wins_over_roleless_cookie()
    {
        var client = await fx.ClientWithCookieAsync(); // authenticated cookie without roles: would be 403
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fx.Token([AuthRoles.Sales]));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/units")).StatusCode);
    }

    [Fact]
    public async Task Authenticated_without_roles_is_403_for_bearer_and_cookie()
    {
        var bearer = fx.ClientWithBearer();
        var r1 = await bearer.GetAsync("/api/v1/variants");
        await ProblemAssert.ProblemAsync(r1, HttpStatusCode.Forbidden, "FORBIDDEN");

        var cookie = await fx.ClientWithCookieAsync();
        var r2 = await cookie.GetAsync("/api/v1/variants");
        await ProblemAssert.ProblemAsync(r2, HttpStatusCode.Forbidden, "FORBIDDEN");
    }

    [Fact]
    public async Task Unknown_role_grants_nothing()
    {
        var response = await fx.ClientWithBearer("Janitor").GetAsync("/api/v1/brands");
        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Forbidden, "FORBIDDEN");
    }

    [Theory]
    [InlineData(AuthRoles.Manager)]
    [InlineData(AuthRoles.Purchasing)]
    [InlineData(AuthRoles.Warehouse)]
    [InlineData(AuthRoles.Shelf)]
    [InlineData(AuthRoles.Sales)]
    public async Task Every_role_can_read_catalog_via_bearer_and_cookie(string role)
    {
        foreach (var path in new[] { "/api/v1/variants", "/api/v1/categories", "/api/v1/brands", "/api/v1/units" })
        {
            Assert.Equal(HttpStatusCode.OK, (await fx.ClientWithBearer(role).GetAsync(path)).StatusCode);
        }

        var cookie = await fx.ClientWithCookieAsync(role);
        Assert.Equal(HttpStatusCode.OK, (await cookie.GetAsync("/api/v1/variants")).StatusCode);
    }

    [Fact]
    public async Task User_with_several_roles_where_one_grants_is_allowed()
    {
        Assert.Equal(HttpStatusCode.OK, (await fx.ClientWithBearer("Janitor", AuthRoles.Sales).GetAsync("/api/v1/units")).StatusCode);
    }

    // ---- check order 401 -> 403 -> 400 -> 404 ----

    [Fact]
    public async Task Unauthenticated_invalid_id_is_401_not_400()
    {
        await ProblemAssert.ProblemAsync(await fx.Anonymous().GetAsync("/api/v1/variants/abc"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAssert.ProblemAsync(await fx.Anonymous().GetAsync("/api/v1/variants?pageSize=0"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Roleless_user_gets_403_before_400_and_404()
    {
        var client = fx.ClientWithBearer();
        await ProblemAssert.ProblemAsync(await client.GetAsync("/api/v1/variants/abc"), HttpStatusCode.Forbidden, "FORBIDDEN");
        await ProblemAssert.ProblemAsync(await client.GetAsync("/api/v1/variants/2147483647"), HttpStatusCode.Forbidden, "FORBIDDEN");
        await ProblemAssert.ProblemAsync(await client.GetAsync("/api/v1/units?sort=nope"), HttpStatusCode.Forbidden, "FORBIDDEN");
    }

    [Fact]
    public async Task Authorized_user_gets_400_before_404()
    {
        var client = fx.ClientWithBearer(AuthRoles.Shelf);
        await ProblemAssert.ValidationAsync(await client.GetAsync("/api/v1/variants/0"), "variantId");
        await ProblemAssert.ProblemAsync(await client.GetAsync("/api/v1/variants/2147483647"), HttpStatusCode.NotFound, "VARIANT_NOT_FOUND");
    }

    // ---- unknown routes and methods ----

    [Fact]
    public async Task Unknown_route_is_401_when_unauthenticated_and_404_NOT_FOUND_when_authenticated()
    {
        await ProblemAssert.ProblemAsync(await fx.Anonymous().GetAsync("/api/v1/nope"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");

        var client = fx.ClientWithBearer(AuthRoles.Shelf);
        await ProblemAssert.ProblemAsync(await client.GetAsync("/api/v1/nope"), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAssert.ProblemAsync(await client.GetAsync("/api/v1/variants/1/extra"), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAssert.ProblemAsync(await client.PostAsync("/api/v1/nope", null), HttpStatusCode.NotFound, "NOT_FOUND");
        await ProblemAssert.ProblemAsync(await client.GetAsync("/api/v2/variants"), HttpStatusCode.NotFound, "NOT_FOUND");
    }

    [Theory]
    [InlineData("/api/v1/variants", "POST,PUT,DELETE")]
    [InlineData("/api/v1/variants/1", "POST,DELETE")] // PUT updateVariant exists since 0.5.2
    [InlineData("/api/v1/categories", "PUT,DELETE")] // POST createCategory exists since 0.5.3
    [InlineData("/api/v1/brands", "PUT,DELETE")] // POST createBrand exists since 0.5.2
    [InlineData("/api/v1/units", "POST,PUT,DELETE")]
    public async Task Unsupported_method_is_405_METHOD_NOT_ALLOWED(string path, string methods)
    {
        var client = fx.ClientWithBearer(AuthRoles.Manager);
        foreach (var method in methods.Split(',').Select(m => new HttpMethod(m)))
        {
            var response = await client.SendAsync(new HttpRequestMessage(method, path));
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");
            Assert.Contains("GET", response.Content.Headers.Allow);
        }
    }

    [Fact]
    public async Task Non_get_method_unauthenticated_is_401()
    {
        var response = await fx.Anonymous().PostAsync("/api/v1/variants", null);
        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

}
