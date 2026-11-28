using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

// Request validation, media types, body limit, method handling and "never a redirect" (contract 0.4.0 check orders).
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class AuthTransportTests(ApiFixture fx)
{
    private const string GoodToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"; // 43 url-safe chars, unknown to the server

    // ---------- 415 ----------

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("application/vnd.api+json")]
    [InlineData("application/ld+json")]
    [InlineData("application/jsonx")]
    [InlineData("multipart/form-data; boundary=x")]
    [InlineData("garbage")]
    public async Task Anonymous_endpoints_reject_other_media_types_with_415_before_validating_the_body(string contentType)
    {
        foreach (var (path, body) in new[]
                 {
                     (AuthHttp.Tokens, "{\"userName\":\"a\",\"password\":\"b\"}"),
                     (AuthHttp.Refresh, $"{{\"refreshToken\":\"{GoodToken}\"}}"),
                     (AuthHttp.Revoke, $"{{\"refreshToken\":\"{GoodToken}\"}}"),
                     (AuthHttp.Tokens, "this is not json at all"), // 415 wins over 400
                 })
        {
            var response = await fx.Anonymous().PostRawAsync(path, body, contentType);
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");
        }
    }

    [Fact]
    public async Task Missing_content_type_is_415_and_json_with_parameters_is_accepted()
    {
        await ProblemAssert.ProblemAsync(
            await fx.Anonymous().PostRawAsync(AuthHttp.Tokens, "{}", contentType: null), HttpStatusCode.UnsupportedMediaType, "UNSUPPORTED_MEDIA_TYPE");

        foreach (var ct in new[] { "application/json; charset=utf-8", "APPLICATION/JSON", "application/json;charset=UTF-8" })
        {
            var response = await fx.Anonymous().PostRawAsync(AuthHttp.Tokens, "{\"userName\":\"nobody\",\"password\":\"x\"}", ct);
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS"); // passed 415 and 400
        }
    }

    [Fact]
    public async Task Operations_without_a_body_ignore_content_type_and_any_body()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);
        var request = new HttpRequestMessage(HttpMethod.Post, AuthHttp.Logout) { Content = new StringContent("<x/>", Encoding.UTF8, "text/xml") };
        request.Headers.Add("X-XSRF-TOKEN", web.Xsrf);
        Assert.Equal(HttpStatusCode.NoContent, (await web.Client.SendAsync(request)).StatusCode);
    }

    // ---------- 400 ----------

    public static TheoryData<string, string[]> BadTokenBodies => new()
    {
        { "{", [] },                                                         // malformed JSON
        { "[]", [] },                                                        // not an object
        { "\"text\"", [] },
        { "null", [] },
        { "", [] },                                                          // missing body
        { "{\"userName\":\"a\",\"userName\":\"b\",\"password\":\"x\"}", [] }, // duplicate member
        { "{\"password\":\"x\"}", ["userName"] },
        { "{\"userName\":\"a\"}", ["password"] },
        { "{\"userName\":null,\"password\":\"x\"}", ["userName"] },
        { "{\"userName\":\"a\",\"password\":null}", ["password"] },
        { "{\"userName\":\"a\",\"password\":123}", ["password"] },
        { "{\"userName\":\"a b\",\"password\":\"x\"}", ["userName"] },
        { "{\"userName\":\"ayşe\",\"password\":\"x\"}", ["userName"] },
        { "{\"userName\":\"a@b.c\",\"password\":\"x\"}", ["userName"] },
        { "{\"userName\":\"\",\"password\":\"x\"}", ["userName"] },
        { "{\"userName\":\"a\",\"password\":\"\"}", ["password"] },
        { "{\"userName\":\"a\",\"password\":\"x\",\"extra\":1}", ["extra"] },  // closed object
        { "{\"userName\":\"a\",\"password\":\"x\",\"deviceLabel\":null}", ["deviceLabel"] },
        { "{\"userName\":\"a\",\"password\":\"x\",\"deviceLabel\":\"\"}", ["deviceLabel"] },
        { "{\"userName\":\"a\",\"password\":\"x\",\"deviceLabel\":\"bad\\nlabel\"}", ["deviceLabel"] },
        { "{\"userName\":\"a\",\"password\":\"x\",\"deviceLabel\":\"bad\\u0007\"}", ["deviceLabel"] },
        { "{\"userName\":\"a\",\"password\":\"x\",\"deviceLabel\":5}", ["deviceLabel"] },
        { "{\"userName\":\"a\",\"password\":\"\\ud800\"}", [] },             // lone surrogate: never a 500
    };

    [Theory]
    [MemberData(nameof(BadTokenBodies))]
    public async Task Invalid_issue_token_bodies_are_400_VALIDATION_FAILED_with_member_keys_only_when_a_member_can_be_named(
        string body, string[] keys)
    {
        var response = await fx.Anonymous().PostRawAsync(AuthHttp.Tokens, body, "application/json");

        if (keys.Length > 0)
        {
            await ProblemAssert.ValidationAsync(response, keys);
        }
        else
        {
            var root = await ProblemAssert.ProblemAsync(response, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
            Assert.False(root.TryGetProperty("errors", out _), "errors must be omitted when no member can be named");
        }
    }

    [Fact]
    public async Task Device_label_boundaries()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        foreach (var (label, expected) in new[] { (new string('l', 100), HttpStatusCode.OK), (new string('l', 101), HttpStatusCode.BadRequest), ("Ayşe'nin iPhone'u", HttpStatusCode.OK) })
        {
            var response = await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password, deviceLabel = label });
            Assert.Equal(expected, response.StatusCode);
        }
    }

    [Theory]
    [InlineData("{}", "refreshToken")]
    [InlineData("{\"refreshToken\":null}", "refreshToken")]
    [InlineData("{\"refreshToken\":\"short\"}", "refreshToken")]
    [InlineData("{\"refreshToken\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"}", "refreshToken")] // 44 chars
    [InlineData("{\"refreshToken\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\"}", "refreshToken")] // padding char
    [InlineData("{\"refreshToken\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+\"}", "refreshToken")] // '+' is not base64url
    [InlineData("{\"refreshToken\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\",\"x\":1}", "x")]
    public async Task Invalid_refresh_and_revoke_bodies_are_400_even_for_revoke_which_never_returns_401(string body, string key)
    {
        await ProblemAssert.ValidationAsync(await fx.Anonymous().PostRawAsync(AuthHttp.Refresh, body, "application/json"), key);
        await ProblemAssert.ValidationAsync(await fx.Anonymous().PostRawAsync(AuthHttp.Revoke, body, "application/json"), key);
    }

    [Fact]
    public async Task User_name_pattern_boundaries_64_chars_ok_65_not()
    {
        await ProblemAssert.ProblemAsync(
            await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = new string('a', 64), password = "x" }), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        await ProblemAssert.ValidationAsync(
            await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = new string('a', 65), password = "x" }), "userName");
        await ProblemAssert.ProblemAsync(
            await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = "A.b_c-9", password = "x" }), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
    }

    [Fact]
    public async Task Validation_errors_never_echo_submitted_values()
    {
        var secret = "S3cret-" + Guid.NewGuid().ToString("N");
        var response = await fx.Anonymous().PostRawAsync(
            AuthHttp.Tokens, $"{{\"userName\":\"bad name {secret}\",\"password\":\"{secret}\",\"deviceLabel\":\"{new string('d', 101)}{secret}\",\"{secret}\":1}}", "application/json");
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("userName", text);
        // Only unknown member NAMES are echoed as keys (documented); values never are.
        Assert.DoesNotContain("bad name", text);
        Assert.DoesNotContain("password\":[\"" + secret, text);
    }

    // ---------- 4096-byte body limit ----------

    private static string PaddedLogin(int totalBytes)
    {
        var core = "{\"userName\":\"nobody\",\"password\":\"x\"}";
        return core + new string(' ', totalBytes - core.Length);
    }

    [Fact]
    public async Task Body_of_4096_bytes_is_processed_and_4097_bytes_is_400_without_413()
    {
        var ok = await fx.Anonymous().PostRawAsync(AuthHttp.Tokens, PaddedLogin(4096), "application/json");
        await ProblemAssert.ProblemAsync(ok, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");

        var tooBig = await fx.Anonymous().PostRawAsync(AuthHttp.Tokens, PaddedLogin(4097), "application/json");
        var root = await ProblemAssert.ProblemAsync(tooBig, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.False(root.TryGetProperty("errors", out _));

        var huge = await fx.Anonymous().PostRawAsync(AuthHttp.Revoke, new string(' ', 200_000), "application/json");
        await ProblemAssert.ProblemAsync(huge, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
    }

    [Fact]
    public async Task Streamed_bodies_without_content_length_are_limited_too()
    {
        foreach (var size in new[] { 4096, 4097 })
        {
            var request = new HttpRequestMessage(HttpMethod.Post, AuthHttp.Tokens) { Content = new UnknownLengthContent(Encoding.UTF8.GetBytes(PaddedLogin(size))) };
            request.Content.Headers.ContentType = new("application/json");
            Assert.Null(request.Content.Headers.ContentLength); // really streamed: no Content-Length
            var response = await fx.Anonymous().SendAsync(request);
            Assert.Equal(size == 4096 ? HttpStatusCode.Unauthorized : HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task Oversize_bodies_are_400_on_login_and_refresh_too()
    {
        var client = ApiFixture.NewClient(fx.Factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(client);
        var login = await client.PostRawAsync(AuthHttp.Login, PaddedLogin(4097), "application/json", xsrf);
        await ProblemAssert.ProblemAsync(login, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        var fits = await client.PostRawAsync(AuthHttp.Login, PaddedLogin(4096), "application/json", xsrf);
        await ProblemAssert.ProblemAsync(fits, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");

        var padded = "{\"refreshToken\":\"" + GoodToken + "\"}";
        var refresh = await fx.Anonymous().PostRawAsync(AuthHttp.Refresh, padded + new string(' ', 4097 - padded.Length), "application/json");
        await ProblemAssert.ProblemAsync(refresh, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        var refreshFits = await fx.Anonymous().PostRawAsync(AuthHttp.Refresh, padded + new string(' ', 4096 - padded.Length), "application/json");
        await ProblemAssert.ProblemAsync(refreshFits, HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
    }

    /// <summary>Request body whose length is not known up front (sent without Content-Length), written in small chunks.</summary>
    private sealed class UnknownLengthContent(byte[] data) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            for (var offset = 0; offset < data.Length; offset += 512)
            {
                await stream.WriteAsync(data.AsMemory(offset, Math.Min(512, data.Length - offset)));
                await stream.FlushAsync();
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    // ---------- never a redirect ----------

    [Fact]
    public async Task Unauthorized_requests_are_401_problem_json_with_a_bearer_challenge_never_3xx()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);
        var revokedCookie = web.SessionCookie;
        await web.Client.PostWithXsrfAsync(AuthHttp.Logout, web.Xsrf);
        var tampered = revokedCookie[..^4] + (revokedCookie.EndsWith("AAAA") ? "BBBB" : "AAAA");

        var clients = new Dictionary<string, HttpClient>
        {
            ["anonymous"] = fx.Anonymous(),
            ["revoked cookie"] = AuthHttp.RawCookieClient(fx.Factory, revokedCookie),
            ["tampered cookie"] = AuthHttp.RawCookieClient(fx.Factory, tampered),
            ["garbage cookie"] = AuthHttp.RawCookieClient(fx.Factory, "not-a-ticket"),
            ["empty cookie"] = AuthHttp.RawCookieClient(fx.Factory, ""),
            ["garbage bearer"] = AuthHttp.BearerClient(fx.Factory, "garbage"),
        };

        foreach (var (name, client) in clients)
        {
            foreach (var accept in new[] { "application/json", "text/html", "*/*", "text/html,application/xhtml+xml" })
            {
                foreach (var path in new[] { "/api/v1/units", "/api/v1/variants/1", AuthHttp.Me, "/api/v1/nope", "/", "/login", "/account/login" })
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, path);
                    request.Headers.TryAddWithoutValidation("Accept", accept);
                    var response = await client.SendAsync(request);

                    var label = $"{name} | {accept} | {path}";
                    Assert.False((int)response.StatusCode is >= 300 and < 400, $"redirect for {label}: {response.StatusCode}");
                    Assert.Null(response.Headers.Location);
                    if (path.StartsWith("/api/"))
                    {
                        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
                        Assert.StartsWith("Bearer", response.Headers.WwwAuthenticate.ToString());
                    }
                }
            }
        }

        // Unsafe methods and the logout route too (cookie only, no CSRF header: unauthenticated callers get 401 first).
        foreach (var client in clients.Values)
        {
            var response = await client.PostAsync(AuthHttp.Logout, null);
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        }
    }

    [Fact]
    public async Task Expired_cookie_session_is_401_not_a_redirect()
    {
        var clock = new OffsetTimeProvider();
        await using var factory = new ApiFactory(fx, "Production") { Clock = clock };
        var web = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]), factory);
        clock.Offset = TimeSpan.FromHours(13);

        foreach (var accept in new[] { "application/json", "text/html" })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/units");
            request.Headers.TryAddWithoutValidation("Accept", accept);
            var response = await AuthHttp.RawCookieClient(factory, web.SessionCookie).SendAsync(request);
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        }
    }

    // ---------- methods (G11) ----------

    [Fact]
    public async Task Wrong_method_on_auth_routes_is_401_when_anonymous_and_405_with_allow_when_authenticated()
    {
        var cases = new (string Path, HttpMethod[] Wrong, string Allow)[]
        {
            (AuthHttp.Login, [HttpMethod.Get, HttpMethod.Put, HttpMethod.Delete], "POST"),
            (AuthHttp.Logout, [HttpMethod.Get, HttpMethod.Delete], "POST"),
            (AuthHttp.Tokens, [HttpMethod.Get, HttpMethod.Put], "POST"),
            (AuthHttp.Refresh, [HttpMethod.Get, HttpMethod.Delete], "POST"),
            (AuthHttp.Revoke, [HttpMethod.Get, HttpMethod.Put], "POST"),
            (AuthHttp.Me, [HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete], "GET"),
            (AuthHttp.Csrf, [HttpMethod.Post, HttpMethod.Delete], "GET"),
        };

        var bearer = fx.ClientWithBearer(AuthRoles.Manager);
        foreach (var (path, wrong, allow) in cases)
        {
            foreach (var method in wrong)
            {
                await ProblemAssert.ProblemAsync(await fx.Anonymous().SendAsync(new HttpRequestMessage(method, path)), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");

                var response = await bearer.SendAsync(new HttpRequestMessage(method, path));
                await ProblemAssert.ProblemAsync(response, HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");
                Assert.Contains(allow, response.Content.Headers.Allow);
            }
        }
    }

    [Fact]
    public async Task Every_mapped_route_is_in_the_method_registry()
    {
        var endpoints = fx.Factory.Services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>().SelectMany(d => d.Endpoints)
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/v1/") == true)
            .ToList();
        Assert.True(endpoints.Count >= 20, "endpoints: " + endpoints.Count);

        foreach (var route in endpoints.GroupBy(e => e.RoutePattern.RawText!))
        {
            var path = route.Key.Replace("{variantId}", "1").Replace("{openingBalanceId}", "1").Replace("{saleId}", "1").Replace("{stockCountId}", "1");
            var allow = YapiMarket.Api.Http.ApiRoutes.AllowedMethods(path);
            Assert.NotNull(allow);
            var methods = route.SelectMany(e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()!.HttpMethods).Order(StringComparer.Ordinal);
            Assert.Equal(allow, string.Join(", ", methods));
        }

        await Task.CompletedTask;
    }

    // ---------- headers ----------

    [Fact]
    public async Task All_auth_responses_carry_no_store()
    {
        var client = fx.Anonymous();
        foreach (var response in new[]
                 {
                     await client.GetAsync(AuthHttp.Csrf),
                     await client.PostRawAsync(AuthHttp.Tokens, "{", "application/json"),
                     await client.PostJsonAsync(AuthHttp.Tokens, new { userName = "nobody", password = "x" }),
                     await client.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = GoodToken }),
                     await client.PostJsonAsync(AuthHttp.Revoke, new { refreshToken = GoodToken }),
                     await client.GetAsync(AuthHttp.Me),
                 })
        {
            Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        }
    }
}
