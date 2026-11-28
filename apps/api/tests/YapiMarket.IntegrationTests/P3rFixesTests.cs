using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Api.Auth;
using YapiMarket.Api.Http;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

// ERP-009 P3R fixes in the Api: F2 (key ring at rest, session id in logs), F3, F6, F9 (deviceLabel), F12.
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class P3rFixesTests(ApiFixture fx)
{
    private const string GoodToken = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    // ---------- F2: key ring encrypted at rest ----------

    private static string NewKeyDirectory() => Path.Combine(Path.GetTempPath(), "ym-dp-p3r-" + Guid.NewGuid().ToString("N"));

    private static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static string[] KeyFileTexts(string dir) =>
        Directory.Exists(dir) ? Directory.GetFiles(dir, "key-*.xml").Select(File.ReadAllText).ToArray() : [];

    private static void Protect(IServiceCollection services)
    {
        // Forces the creation (and persistence) of a key.
        using var provider = services.BuildServiceProvider();
        var protector = provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("test");
        Assert.Equal("payload", protector.Unprotect(protector.Protect("payload")));
    }

    private static string WriteTestCertificate(out string password)
    {
        password = "Cert-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=ym-test-dp", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var path = Path.Combine(Path.GetTempPath(), "ym-dp-cert-" + Guid.NewGuid().ToString("N") + ".pfx");
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));
        return path;
    }

    [Fact]
    public async Task Production_key_ring_files_are_encrypted_with_dpapi_on_windows_and_not_plaintext()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is Windows-only");
        var dir = NewKeyDirectory();
        try
        {
            await using var factory = new ApiFactory(fx, "Production") { Settings = new() { ["DataProtection:KeysPath"] = dir } };
            Assert.Equal(HttpStatusCode.NoContent, (await ApiFixture.NewClient(factory).GetAsync(AuthHttp.Csrf)).StatusCode);

            var files = KeyFileTexts(dir);
            Assert.NotEmpty(files);
            foreach (var xml in files)
            {
                Assert.Contains("<encryptedKey", xml);
                Assert.Contains("Windows DPAPI", xml);
                Assert.DoesNotContain("in an unencrypted form", xml);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Non_windows_host_outside_development_without_a_certificate_fails_startup()
    {
        var config = Config(new() { ["DataProtection:KeysPath"] = NewKeyDirectory() });

        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddApiDataProtection(config, isDevelopment: false, isWindows: false));
        Assert.Contains("certificate", ex.Message);
        Assert.Contains("DataProtection:Certificate:Path", ex.Message);
    }

    [Fact]
    public void Missing_keys_path_outside_development_fails_even_with_a_certificate()
    {
        var cert = WriteTestCertificate(out var password);
        try
        {
            var config = Config(new() { ["DataProtection:Certificate:Path"] = cert, ["DataProtection:Certificate:Password"] = password });
            var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddApiDataProtection(config, false, isWindows: false));
            Assert.Contains("DataProtection:KeysPath", ex.Message);
        }
        finally
        {
            File.Delete(cert);
        }
    }

    [Fact]
    public void Certificate_protection_encrypts_the_key_ring_and_the_ring_stays_usable()
    {
        var dir = NewKeyDirectory();
        var cert = WriteTestCertificate(out var password);
        try
        {
            var config = Config(new()
            {
                ["DataProtection:KeysPath"] = dir,
                ["DataProtection:Certificate:Path"] = cert,
                ["DataProtection:Certificate:Password"] = password,
            });
            var services = new ServiceCollection();
            services.AddApiDataProtection(config, isDevelopment: false, isWindows: false); // behaves like a Linux/macOS host
            Protect(services);

            var files = KeyFileTexts(dir);
            Assert.NotEmpty(files);
            foreach (var xml in files)
            {
                Assert.Contains("encryptedSecret", xml);
                Assert.Contains("EncryptedData", xml);
                Assert.DoesNotContain("in an unencrypted form", xml);
            }

            // A second host with the same certificate reads the existing ring (restart works).
            var again = new ServiceCollection();
            again.AddApiDataProtection(config, false, isWindows: false);
            Protect(again);
        }
        finally
        {
            File.Delete(cert);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("missing-file")]
    [InlineData("wrong-password")]
    [InlineData("both")]
    [InlineData("unknown-thumbprint")]
    public void Unusable_certificate_configuration_fails_startup_without_leaking_the_password(string scenario)
    {
        var cert = WriteTestCertificate(out var password);
        try
        {
            var values = new Dictionary<string, string?> { ["DataProtection:KeysPath"] = NewKeyDirectory() };
            switch (scenario)
            {
                case "missing-file": values["DataProtection:Certificate:Path"] = cert + ".nope"; break;
                case "wrong-password": values["DataProtection:Certificate:Path"] = cert; values["DataProtection:Certificate:Password"] = "wrong-" + password; break;
                case "both": values["DataProtection:Certificate:Path"] = cert; values["DataProtection:Certificate:Thumbprint"] = "ABCD"; break;
                default: values["DataProtection:Certificate:Thumbprint"] = new string('A', 40); break;
            }

            var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddApiDataProtection(Config(values), false, isWindows: false));
            Assert.DoesNotContain(password, ex.ToString());
        }
        finally
        {
            File.Delete(cert);
        }
    }

    [Fact]
    public void Development_does_not_require_protection()
    {
        var config = Config(new() { ["DataProtection:KeysPath"] = NewKeyDirectory() });
        new ServiceCollection().AddApiDataProtection(config, isDevelopment: true, isWindows: false); // no throw
        new ServiceCollection().AddApiDataProtection(Config([]), isDevelopment: true, isWindows: false);
    }

    // ---------- F2: session id in logs ----------

    [Fact]
    public async Task Security_logs_carry_a_short_session_hash_never_the_raw_session_id()
    {
        var logs = new CapturingLoggerProvider();
        await using var factory = new ApiFactory(fx, "Production") { Logs = logs };
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var session = await fx.SignInMobileAsync(user, factory);
        await ApiFixture.NewClient(factory).PostJsonAsync(AuthHttp.Revoke, new { refreshToken = session.RefreshToken });
        var web = await fx.SignInWebAsync(user, factory);
        var webSessionId = (await AuthHttp.SessionsOfAsync(fx, user.Id)).Last().Id;
        await web.Client.PostWithXsrfAsync(AuthHttp.Logout, web.Xsrf);

        foreach (var sid in new[] { session.SessionId, webSessionId })
        {
            Assert.Contains(logs.Entries, e => e.Contains("Security event") && e.Contains(SessionIdLogHash.Short(sid)));
            foreach (var entry in logs.Entries)
            {
                Assert.DoesNotContain(sid.ToString("D"), entry, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(sid.ToString("N"), entry, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.Contains(logs.Entries, e => e.Contains("Security event") && e.Contains(user.Id.ToString("D"))); // user id is kept
    }

    // ---------- F3: token operations are exempt from CSRF ----------

    [Fact]
    public async Task Token_operations_work_without_xsrf_header_for_a_browser_that_holds_a_session_cookie()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);
        var other = await fx.SignInMobileAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));

        var issue = await web.Client.PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password });
        Assert.Equal(HttpStatusCode.OK, issue.StatusCode);
        var refresh = await web.Client.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = other.RefreshToken });
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        var rotated = await ApiFixture.ParseMobileAsync(other.User, refresh);
        await ProblemAssert.ProblemAsync(
            await web.Client.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = GoodToken }), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
        Assert.Equal(HttpStatusCode.NoContent, (await web.Client.PostJsonAsync(AuthHttp.Revoke, new { refreshToken = rotated.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await web.Client.PostRawAsync(AuthHttp.Tokens, "{}", "text/plain")).StatusCode);

        // Path spelling variants are exempt exactly as routing matches them.
        Assert.Equal(HttpStatusCode.OK, (await web.Client.PostJsonAsync("/API/V1/AUTH/TOKEN/", new { userName = user.UserName, password = user.Password })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await web.Client.PostJsonAsync("/api/v1/auth/token", new { userName = user.UserName, password = user.Password })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await web.Client.PostJsonAsync("/Api/V1/Auth/Token/Revoke/", new { refreshToken = GoodToken })).StatusCode);
        await ProblemAssert.ProblemAsync(
            await web.Client.PostJsonAsync("/API/V1/AUTH/TOKEN/REFRESH", new { refreshToken = GoodToken }), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");

        // Everything else cookie-authenticated is still protected.
        await ProblemAssert.ProblemAsync(await web.Client.PostWithXsrfAsync(AuthHttp.Logout, null), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        await ProblemAssert.ProblemAsync(await web.Client.PostWithXsrfAsync("/api/v1/auth/token/other", null), HttpStatusCode.Forbidden, "CSRF_TOKEN_INVALID");
        Assert.False((await AuthHttp.SessionsOfAsync(fx, user.Id)).First().RevokedAt.HasValue); // the web session was not touched by token calls
    }

    // ---------- F6: rate-limit buckets ----------

    private ApiFactory Limited(int permit) => new(fx, "Production")
    {
        Settings = new()
        {
            ["RateLimiting:Auth:PermitLimit"] = permit.ToString(),
            ["RateLimiting:Auth:CsrfPermitLimit"] = permit.ToString(),
            ["RateLimiting:Auth:WindowSeconds"] = "60",
        },
    };

    [Fact]
    public async Task Path_spelling_variants_share_one_rate_limit_bucket()
    {
        await using var factory = Limited(3);
        var client = ApiFixture.NewClient(factory);
        const string Ip = "192.0.2.61";
        var variants = new[] { AuthHttp.Refresh, "/api/v1/auth/token/refresh/", "/API/V1/AUTH/TOKEN/REFRESH", "/Api/V1/Auth/Token/Refresh/" };
        foreach (var path in variants.Take(3))
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.PostJsonAsync(path, new { refreshToken = GoodToken }, remoteIp: Ip)).StatusCode);
        }

        var throttled = await client.PostJsonAsync(variants[3], new { refreshToken = GoodToken }, remoteIp: Ip);
        await ProblemAssert.ProblemAsync(throttled, HttpStatusCode.TooManyRequests, "RATE_LIMITED");
    }

    [Fact]
    public async Task Login_and_issue_token_share_one_per_ip_credential_budget_and_other_operations_are_unaffected()
    {
        await using var factory = Limited(3);
        var client = ApiFixture.NewClient(factory);
        const string Ip = "192.0.2.62";
        var creds = new { userName = "nobody", password = "x" };

        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.PostJsonAsync(AuthHttp.Login, creds, xsrf: "bad", remoteIp: Ip)).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.PostJsonAsync(AuthHttp.Tokens, creds, remoteIp: Ip)).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.PostJsonAsync("/API/V1/AUTH/LOGIN/", creds, xsrf: "bad", remoteIp: Ip)).StatusCode);

        // The combined budget (3) is used up: both operations are now throttled for this IP.
        await ProblemAssert.ProblemAsync(await client.PostJsonAsync(AuthHttp.Tokens, creds, remoteIp: Ip), HttpStatusCode.TooManyRequests, "RATE_LIMITED");
        await ProblemAssert.ProblemAsync(await client.PostJsonAsync(AuthHttp.Login, creds, xsrf: "bad", remoteIp: Ip), HttpStatusCode.TooManyRequests, "RATE_LIMITED");

        // refresh, revoke and csrf keep their own buckets; another IP has its own credential budget.
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = GoodToken }, remoteIp: Ip)).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.PostJsonAsync(AuthHttp.Revoke, new { refreshToken = GoodToken }, remoteIp: Ip)).StatusCode);
        var csrf = new HttpRequestMessage(HttpMethod.Get, AuthHttp.Csrf);
        csrf.Headers.TryAddWithoutValidation(TestRemoteAddressStartupFilter.Header, Ip);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(csrf)).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.PostJsonAsync(AuthHttp.Tokens, creds, remoteIp: "192.0.2.63")).StatusCode);
    }

    // ---------- F9: deviceLabel / error keys ----------

    [Theory]
    [InlineData("evil\\u202Elabel")]            // RIGHT-TO-LEFT OVERRIDE (Cf)
    [InlineData("zero\\u200Bwidth")]            // ZERO WIDTH SPACE (Cf)
    [InlineData("bom\\uFEFFlabel")]             // BOM / ZWNBSP (Cf)
    [InlineData("tag\\uDB40\\uDC41here")]       // U+E0041 TAG LATIN CAPITAL LETTER A (supplementary Cf)
    [InlineData("line\\u2028sep")]              // LINE SEPARATOR
    [InlineData("para\\u2029sep")]              // PARAGRAPH SEPARATOR
    [InlineData("lone\\ud800surrogate")]        // unpaired surrogate
    [InlineData("nul\\u0000byte")]
    public async Task Device_label_with_format_separator_or_surrogate_characters_is_400(string escaped)
    {
        // The InlineData text holds JSON escape sequences (backslash-u), which the server decodes.
        var body = "{\"userName\":\"nobody\",\"password\":\"x\",\"deviceLabel\":\"" + escaped + "\"}";
        await ProblemAssert.ValidationAsync(await fx.Anonymous().PostRawAsync(AuthHttp.Tokens, body, "application/json"), "deviceLabel");
    }

    [Fact]
    public async Task Device_label_with_ordinary_unicode_text_and_emoji_is_accepted()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        foreach (var label in new[] { "Ayşe'nin iPhone'u", "Telefon \U0001F4F1", "日本語端末" })
        {
            var response = await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password, deviceLabel = label });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public void Unknown_member_keys_are_stripped_of_control_and_format_characters_and_cut_to_64()
    {
        Assert.Equal("evilkey", AuthRequestBody.SafeName("evil" + (char)0x202E + "key"));
        Assert.Equal("ab", AuthRequestBody.SafeName("a" + (char)0x200B + "b" + (char)7));
        Assert.Equal("ab", AuthRequestBody.SafeName("a" + (char)0x2028 + "b"));
        Assert.Equal("ab", AuthRequestBody.SafeName("a\uD800b"));
        Assert.Equal("x", AuthRequestBody.SafeName("x\U000E0041"));
        Assert.Equal(64, AuthRequestBody.SafeName(new string('k', 200)).Length);
        var emoji = string.Concat(Enumerable.Repeat("\U0001F600", 40)); // 80 UTF-16 units: must be cut on a pair boundary
        var cut = AuthRequestBody.SafeName(emoji);
        Assert.Equal(64, cut.Length);
        Assert.False(char.IsHighSurrogate(cut[^1]));
    }

    [Fact]
    public async Task Unknown_member_with_format_characters_is_reported_under_a_sanitised_key()
    {
        var body = "{\"userName\":\"nobody\",\"password\":\"x\",\"ke\\u202Ey\":1}";
        var root = await ProblemAssert.ValidationAsync(await fx.Anonymous().PostRawAsync(AuthHttp.Tokens, body, "application/json"), "key");
        Assert.DoesNotContain(((char)0x202E).ToString(), root.ToString(), StringComparison.Ordinal);
    }

    // ---------- F12: case-insensitive route matching ----------

    [Theory]
    [InlineData("/API/V1/VARIANTS", "GET")]
    [InlineData("/Api/V1/Variants/1", "GET, PUT")]
    [InlineData("/API/V1/ATTRIBUTE-DEFINITIONS/7/OPTIONS", "PUT")] // 0.5.3
    [InlineData("/API/V1/AUTH/LOGIN", "POST")]
    [InlineData("/API/V1/AUTH/ME", "GET")]
    public async Task Known_routes_hit_with_another_method_are_405_whatever_the_path_case(string path, string allow)
    {
        var bearer = fx.ClientWithBearer(AuthRoles.Manager);
        var wrong = allow.Contains("POST") ? HttpMethod.Get : HttpMethod.Post;

        var response = await bearer.SendAsync(new HttpRequestMessage(wrong, path));

        await ProblemAssert.ProblemAsync(response, HttpStatusCode.MethodNotAllowed, "METHOD_NOT_ALLOWED");
        Assert.Equal(allow, string.Join(", ", response.Content.Headers.Allow));
        Assert.Equal(allow, ApiRoutes.AllowedMethods(path));
    }

    [Fact]
    public async Task Upper_case_api_paths_still_require_authentication_and_unknown_ones_are_404()
    {
        await ProblemAssert.ProblemAsync(await fx.Anonymous().GetAsync("/API/V1/UNITS"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAssert.ProblemAsync(await fx.Anonymous().PostAsync("/API/V1/VARIANTS", null), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAssert.ProblemAsync(await fx.ClientWithBearer(AuthRoles.Shelf).GetAsync("/API/V1/NOPE"), HttpStatusCode.NotFound, "NOT_FOUND");
        Assert.Equal(HttpStatusCode.OK, (await fx.ClientWithBearer(AuthRoles.Shelf).GetAsync("/API/V1/UNITS")).StatusCode);
    }
}
