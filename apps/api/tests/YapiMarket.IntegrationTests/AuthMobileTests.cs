using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using YapiMarket.Api.Auth;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

// Mobile channel (bearer access token + rotating refresh token) over the real pipeline and LocalDB (RCSI ON).
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class AuthMobileTests(ApiFixture fx)
{
    private async Task<HttpResponseMessage> RefreshAsync(string token, HttpClient? client = null) =>
        await (client ?? fx.Anonymous()).PostJsonAsync(AuthHttp.Refresh, new { refreshToken = token });

    // ---------- issueToken ----------

    [Fact]
    public async Task Issue_token_returns_the_contract_shape_with_a_wellformed_jwt_and_no_cookie()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Warehouse]);
        var client = fx.Anonymous();
        client.DefaultRequestHeaders.TryAddWithoutValidation(TestRemoteAddressStartupFilter.Header, "198.51.100.20");

        var before = DateTimeOffset.UtcNow;
        var response = await client.PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password, deviceLabel = "Ayşe's iPhone" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var body = (await ApiFixture.JsonAsync(response)).RootElement;
        Assert.Equal(["accessToken", "accessTokenExpiresAt", "refreshToken", "refreshTokenExpiresAt", "tokenType", "user"],
            body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("Bearer", body.GetProperty("tokenType").GetString());
        Assert.Matches("^[A-Za-z0-9_-]{43}$", body.GetProperty("refreshToken").GetString()!);
        Assert.EndsWith("Z", body.GetProperty("accessTokenExpiresAt").GetString());
        Assert.EndsWith("Z", body.GetProperty("refreshTokenExpiresAt").GetString());

        // Access token structure (ADR-038 D2): HS256, typ=at+jwt, kid, claims iss aud sub sid jti iat nbf exp and nothing else.
        var jwt = new JsonWebTokenHandler().ReadJsonWebToken(body.GetProperty("accessToken").GetString()!);
        Assert.Equal("HS256", jwt.Alg);
        Assert.Equal("at+jwt", jwt.Typ);
        Assert.Equal(ApiFixture.ActiveKid, jwt.Kid);
        Assert.Equal(["aud", "exp", "iat", "iss", "jti", "nbf", "sid", "sub"], jwt.Claims.Select(c => c.Type).Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(ApiFixture.Issuer, jwt.Issuer);
        Assert.Equal(user.Id.ToString(), jwt.Subject);
        Assert.Equal(TimeSpan.FromMinutes(15), jwt.ValidTo - jwt.ValidFrom);
        Assert.Equal(DateTimeOffset.Parse(body.GetProperty("accessTokenExpiresAt").GetString()!).ToUnixTimeSeconds(), new DateTimeOffset(jwt.ValidTo).ToUnixTimeSeconds());

        // Refresh token lives 7 days from now.
        var refreshExpiry = DateTimeOffset.Parse(body.GetProperty("refreshTokenExpiresAt").GetString()!);
        Assert.InRange(refreshExpiry, before.AddDays(7).AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(7).AddMinutes(1));

        var me = body.GetProperty("user");
        Assert.Equal(user.Id, me.GetProperty("userId").GetGuid());
        Assert.Equal(["Warehouse"], me.GetProperty("roles").EnumerateArray().Select(e => e.GetString()));

        // Session row: Mobile, 7 d idle, 30 d absolute, label and IP stored.
        var row = Assert.Single(await AuthHttp.SessionsOfAsync(fx, user.Id));
        Assert.Equal("Mobile", row.Channel.ToString());
        Assert.Equal("Ayşe's iPhone", row.DeviceLabel);
        Assert.Equal("198.51.100.20", row.CreatedIp);
        Assert.Equal(TimeSpan.FromDays(7), row.IdleExpiresAt - row.CreatedAt);
        Assert.Equal(TimeSpan.FromDays(30), row.AbsoluteExpiresAt - row.CreatedAt);
    }

    [Fact]
    public async Task Refresh_tokens_are_stored_only_as_sha256_hashes_T6()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var session = await fx.SignInMobileAsync(user);

        await using var db = fx.Db.CreateContext();
        var rows = await db.RefreshTokens.AsNoTracking().Where(t => t.SessionId == session.SessionId).ToListAsync();
        var row = Assert.Single(rows);
        Assert.Equal(32, row.TokenHash.Length);
        Assert.Equal(AuthHttp.Sha256(session.RefreshToken), row.TokenHash);
        Assert.NotEqual(System.Text.Encoding.UTF8.GetBytes(session.RefreshToken), row.TokenHash);

        // Nothing in the user's own row equals a plaintext secret either.
        var stored = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.NotEqual(user.Password, stored.PasswordHash);
        Assert.StartsWith("AQAAAA", stored.PasswordHash); // Identity V3 format marker
    }

    [Fact]
    public async Task Issue_token_failures_do_not_set_cookies_and_send_the_bearer_challenge()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var response = await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = "nope" });

        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Empty(await AuthHttp.SessionsOfAsync(fx, user.Id));
    }

    [Fact]
    public async Task Two_devices_have_two_independent_sessions()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var phone = await fx.SignInMobileAsync(user, deviceLabel: "phone");
        var tablet = await fx.SignInMobileAsync(user, deviceLabel: "tablet");

        Assert.NotEqual(phone.SessionId, tablet.SessionId);
        await RefreshAsync(phone.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, (await AuthHttp.BearerClient(fx.Factory, tablet.AccessToken).GetAsync("/api/v1/units")).StatusCode);

        var revoke = await fx.Anonymous().PostJsonAsync(AuthHttp.Revoke, new { refreshToken = phone.RefreshToken });
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AuthHttp.BearerClient(fx.Factory, tablet.AccessToken).GetAsync("/api/v1/units")).StatusCode);
    }

    // ---------- refresh ----------

    [Fact]
    public async Task Refresh_rotates_both_tokens_and_the_old_refresh_token_is_dead()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var first = await fx.SignInMobileAsync(user);

        var response = await RefreshAsync(first.RefreshToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var second = await ApiFixture.ParseMobileAsync(user, response);
        Assert.Equal(first.SessionId, second.SessionId);
        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        Assert.NotEqual(first.AccessToken, second.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await AuthHttp.BearerClient(fx.Factory, second.AccessToken).GetAsync("/api/v1/units")).StatusCode);
    }

    [Fact]
    public async Task Refresh_failures_all_look_the_same_401_REFRESH_TOKEN_INVALID_with_bearer_challenge()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var session = await fx.SignInMobileAsync(user);
        var bodies = new List<string>();

        foreach (var token in new[] { new string('A', 43), RandomToken() })
        {
            var response = await RefreshAsync(token);
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
            Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
            Assert.False(response.Headers.Contains("Set-Cookie"));
            bodies.Add(await AuthHttp.StableProblemAsync(response));
        }

        // consumed token (reuse) answers with the very same body
        var rotated = await RefreshAsync(session.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        bodies.Add(await AuthHttp.StableProblemAsync(await RefreshAsync(session.RefreshToken)));

        Assert.Single(bodies.Distinct());
    }

    private static string RandomToken() =>
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public async Task Reuse_of_a_consumed_refresh_token_revokes_the_session_and_kills_every_token_T4()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var r1 = await fx.SignInMobileAsync(user);
        var r2 = await ApiFixture.ParseMobileAsync(user, await RefreshAsync(r1.RefreshToken));
        Assert.Equal(HttpStatusCode.OK, (await AuthHttp.BearerClient(fx.Factory, r2.AccessToken).GetAsync("/api/v1/units")).StatusCode);

        // Replay of R1 (consumed): 401, session revoked with TokenReuse.
        await ProblemAssert.ProblemAsync(await RefreshAsync(r1.RefreshToken), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");

        var session = await AuthHttp.SessionAsync(fx, r1.SessionId);
        Assert.Equal("TokenReuse", session.RevokedReason?.ToString());

        // R2 (the legitimate newest token) is dead, the access tokens of the family are rejected immediately.
        await ProblemAssert.ProblemAsync(await RefreshAsync(r2.RefreshToken), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
        await ProblemAssert.ProblemAsync(await AuthHttp.BearerClient(fx.Factory, r2.AccessToken).GetAsync("/api/v1/units"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAssert.ProblemAsync(await AuthHttp.BearerClient(fx.Factory, r1.AccessToken).GetAsync(AuthHttp.Me), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Twelve_parallel_refreshes_of_the_same_token_yield_exactly_one_200_T5()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var start = await fx.SignInMobileAsync(user);
        const int Parallel = 12;
        var gate = new TaskCompletionSource();

        var tasks = Enumerable.Range(0, Parallel).Select(async _ =>
        {
            using var client = fx.Anonymous();
            await gate.Task;
            return await RefreshAsync(start.RefreshToken, client);
        }).ToArray();
        await Task.Delay(100);
        gate.SetResult();
        var responses = await Task.WhenAll(tasks);

        var ok = responses.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
        var rejected = responses.Where(r => r.StatusCode != HttpStatusCode.OK).ToList();
        Assert.Single(ok);
        Assert.Equal(Parallel - 1, rejected.Count);
        foreach (var r in rejected)
        {
            await ProblemAssert.ProblemAsync(r, HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
        }

        // Losing the race is reuse: the session ends up revoked, so even the winner's tokens are dead.
        var winner = await ApiFixture.ParseMobileAsync(user, ok[0]);
        var session = await AuthHttp.SessionAsync(fx, start.SessionId);
        Assert.Equal("TokenReuse", session.RevokedReason?.ToString());
        await ProblemAssert.ProblemAsync(await AuthHttp.BearerClient(fx.Factory, winner.AccessToken).GetAsync("/api/v1/units"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAssert.ProblemAsync(await RefreshAsync(winner.RefreshToken), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");

        // Exactly two token rows exist (the consumed original and the winner's replacement); no 500s happened.
        await using var db = fx.Db.CreateContext();
        Assert.Equal(2, await db.RefreshTokens.CountAsync(t => t.SessionId == start.SessionId));
    }

    [Fact]
    public async Task Refresh_expires_after_7_days_of_idleness_and_never_extends_past_the_30_day_cap()
    {
        var clock = new OffsetTimeProvider();
        await using var factory = new ApiFactory(fx, "Production") { Clock = clock };
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var session = await fx.SignInMobileAsync(user, factory);

        // 7 days of idleness: dead.
        clock.Offset = TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1);
        await ProblemAssert.ProblemAsync(await RefreshAsync(session.RefreshToken, ApiFixture.NewClient(factory)), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");

        // New session: rotate every 6 days up to day 24, then day 29; expiry is capped at day 30.
        clock.Offset = TimeSpan.Zero;
        var live = await fx.SignInMobileAsync(user, factory);
        var liveCreated = (await AuthHttp.SessionAsync(fx, live.SessionId)).CreatedAt;
        var token = live.RefreshToken;
        MobileSession current = live;
        foreach (var days in new[] { 6, 12, 18, 24 })
        {
            clock.Offset = TimeSpan.FromDays(days);
            var response = await RefreshAsync(token, ApiFixture.NewClient(factory));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            current = await ApiFixture.ParseMobileAsync(user, response);
            token = current.RefreshToken;
            var expiry = DateTimeOffset.Parse(current.Body.GetProperty("refreshTokenExpiresAt").GetString()!);
            Assert.True(expiry <= liveCreated.AddDays(30), $"day {days}: {expiry:o} exceeds the cap");
        }

        var capped = DateTimeOffset.Parse(current.Body.GetProperty("refreshTokenExpiresAt").GetString()!);
        Assert.InRange(capped, liveCreated.AddDays(30).AddSeconds(-1), liveCreated.AddDays(30).AddSeconds(1)); // day 24 + 7 d = 31 -> 30

        clock.Offset = TimeSpan.FromDays(30) + TimeSpan.FromMinutes(1);
        await ProblemAssert.ProblemAsync(await RefreshAsync(token, ApiFixture.NewClient(factory)), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
    }

    // ---------- revoke (T3) ----------

    [Fact]
    public async Task Revoke_ends_the_session_immediately_for_the_access_token_and_the_refresh_token_T3()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var s = await fx.SignInMobileAsync(user);
        var bearer = AuthHttp.BearerClient(fx.Factory, s.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await bearer.GetAsync("/api/v1/units")).StatusCode);

        var response = await fx.Anonymous().PostJsonAsync(AuthHttp.Revoke, new { refreshToken = s.RefreshToken });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        await ProblemAssert.ProblemAsync(await bearer.GetAsync("/api/v1/units"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAssert.ProblemAsync(await RefreshAsync(s.RefreshToken), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");
        Assert.Equal("Logout", (await AuthHttp.SessionAsync(fx, s.SessionId)).RevokedReason?.ToString());
    }

    [Fact]
    public async Task Revoke_is_always_204_whatever_the_token_state_and_a_consumed_token_still_revokes_its_session()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var first = await fx.SignInMobileAsync(user);
        var second = await ApiFixture.ParseMobileAsync(user, await RefreshAsync(first.RefreshToken));

        foreach (var token in new[] { RandomToken(), new string('A', 43), first.RefreshToken /* consumed */ })
        {
            Assert.Equal(HttpStatusCode.NoContent, (await fx.Anonymous().PostJsonAsync(AuthHttp.Revoke, new { refreshToken = token })).StatusCode);
        }

        Assert.True((await AuthHttp.SessionAsync(fx, first.SessionId)).RevokedAt.HasValue); // via the consumed token
        // repeated + already revoked
        Assert.Equal(HttpStatusCode.NoContent, (await fx.Anonymous().PostJsonAsync(AuthHttp.Revoke, new { refreshToken = second.RefreshToken })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await fx.Anonymous().PostJsonAsync(AuthHttp.Revoke, new { refreshToken = second.RefreshToken })).StatusCode);
    }

    [Fact]
    public async Task Auth_endpoints_ignore_a_stale_session_cookie_and_never_set_cookies()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var web = await fx.SignInWebAsync(user);
        var mobile = await fx.SignInMobileAsync(user);
        await web.Client.PostWithXsrfAsync(AuthHttp.Logout, web.Xsrf); // the cookie is now stale

        var client = AuthHttp.RawCookieClient(fx.Factory, web.SessionCookie);
        foreach (var response in new[]
                 {
                     await client.PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password }),
                     await client.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = mobile.RefreshToken }),
                     await client.PostJsonAsync(AuthHttp.Revoke, new { refreshToken = RandomToken() }),
                 })
        {
            Assert.False(response.Headers.Contains("Set-Cookie"), "no cookie may be set by token endpoints");
        }
    }

    // ---------- session / user state (T3, D1) ----------

    [Fact]
    public async Task Deactivation_kills_existing_sessions_immediately_and_blocks_new_ones_T3()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Manager]);
        var web = await fx.SignInWebAsync(user);
        var mobile = await fx.SignInMobileAsync(user);
        var bearer = AuthHttp.BearerClient(fx.Factory, mobile.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await web.Client.GetAsync("/api/v1/units")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bearer.GetAsync("/api/v1/units")).StatusCode);

        // Only the flag is flipped (no revoke yet): the per-request user check alone rejects both channels at once.
        await AuthHttp.SetActiveAsync(fx, user.Id, false);
        await ProblemAssert.ProblemAsync(await web.Client.GetAsync("/api/v1/units"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAssert.ProblemAsync(await bearer.GetAsync("/api/v1/units"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        await ProblemAssert.ProblemAsync(await RefreshAsync(mobile.RefreshToken), HttpStatusCode.Unauthorized, "REFRESH_TOKEN_INVALID");

        // The administrator action: revoke all sessions of the user.
        Assert.True(await AuthHttp.RevokeAllAsync(fx.Factory, user.Id) >= 0);
        await AuthHttp.SetActiveAsync(fx, user.Id, true);
        await ProblemAssert.ProblemAsync(await web.Client.GetAsync("/api/v1/units"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED"); // stays dead after reactivation
        await ProblemAssert.ProblemAsync(await bearer.GetAsync("/api/v1/units"), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Correct_password_on_a_disabled_account_is_ACCOUNT_DISABLED_wrong_password_is_not()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf], isActive: false);

        var disabled = await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password });
        await ProblemAssert.ProblemAsync(disabled, HttpStatusCode.Unauthorized, "ACCOUNT_DISABLED");
        Assert.Equal("Bearer", disabled.Headers.WwwAuthenticate.ToString());

        var wrong = await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = "wrong" });
        await ProblemAssert.ProblemAsync(wrong, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");

        var client = ApiFixture.NewClient(fx.Factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(client);
        var web = await client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = user.Password }, xsrf);
        await ProblemAssert.ProblemAsync(web, HttpStatusCode.Unauthorized, "ACCOUNT_DISABLED");
        Assert.Empty(await AuthHttp.SessionsOfAsync(fx, user.Id));
    }

}
