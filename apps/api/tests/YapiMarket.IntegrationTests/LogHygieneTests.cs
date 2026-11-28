using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Api.Auth;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

// T13: nothing secret may reach any log sink, at Trace level, across success and failure paths of both channels.
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class LogHygieneTests(ApiFixture fx)
{
    [Fact]
    public async Task No_password_token_hash_cookie_or_header_value_is_ever_logged_at_trace_level()
    {
        var logs = new CapturingLoggerProvider();
        await using var factory = new ApiFactory(fx, "Production") { Logs = logs };

        var user = await fx.CreateUserAsync([AuthRoles.Manager]);
        var secrets = new Dictionary<string, string>
        {
            ["password"] = user.Password,
            ["wrong password"] = "Wr0ng-" + Guid.NewGuid().ToString("N"),
            ["body junk"] = "junk-" + Guid.NewGuid().ToString("N"),
        };
        string storedHash;
        await using (var db = fx.Db.CreateContext())
        {
            storedHash = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).PasswordHash!;
        }

        secrets["password hash"] = storedHash;

        // ---- web: csrf, failed login, login, me, authorized + csrf failures, logout ----
        var web = ApiFixture.NewClient(factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(web);
        secrets["xsrf token"] = xsrf;
        await web.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = secrets["wrong password"] }, xsrf);
        await web.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = secrets["wrong password"] }, "forged-" + secrets["body junk"]);
        var login = await web.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = user.Password }, xsrf);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = ApiFixture.SetCookieValue(login, AuthConstants.CookieName)!;
        secrets["session cookie"] = cookie;
        var newXsrf = ApiFixture.SetCookieValue(login, AuthConstants.XsrfCookieName)!;
        secrets["new xsrf token"] = newXsrf;
        await web.GetAsync(AuthHttp.Me);
        await web.GetAsync("/api/v1/units");
        await web.PostWithXsrfAsync("/api/v1/nope", "bad-" + secrets["body junk"]); // CSRF failure
        await AuthHttp.RawCookieClient(factory, cookie[..^3] + "zzz").GetAsync(AuthHttp.Me); // tampered cookie
        await web.PostWithXsrfAsync(AuthHttp.Logout, newXsrf);
        await AuthHttp.RawCookieClient(factory, cookie).GetAsync(AuthHttp.Me); // revoked cookie

        // ---- mobile: issue, refresh, reuse, revoke, bad bodies, invalid bearer ----
        var issued = await fx.SignInMobileAsync(user, factory);
        secrets["access token 1"] = issued.AccessToken;
        secrets["refresh token 1"] = issued.RefreshToken;
        secrets["refresh token 1 sha256 hex"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(issued.RefreshToken)));
        secrets["refresh token 1 sha256 base64"] = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(issued.RefreshToken)));
        var anonymous = ApiFixture.NewClient(factory);
        var refreshed = await anonymous.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = issued.RefreshToken });
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var second = await ApiFixture.ParseMobileAsync(user, refreshed);
        secrets["access token 2"] = second.AccessToken;
        secrets["refresh token 2"] = second.RefreshToken;
        await anonymous.PostJsonAsync(AuthHttp.Refresh, new { refreshToken = issued.RefreshToken }); // reuse -> revoked
        await anonymous.PostJsonAsync(AuthHttp.Revoke, new { refreshToken = second.RefreshToken });
        await anonymous.PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = secrets["wrong password"] });
        await anonymous.PostRawAsync(AuthHttp.Tokens, "{\"userName\":\"" + secrets["body junk"] + " x\",\"password\":\"" + secrets["body junk"] + "\"", "application/json");
        await anonymous.PostRawAsync(AuthHttp.Tokens, secrets["body junk"], "text/plain");
        await AuthHttp.BearerClient(factory, issued.AccessToken).GetAsync(AuthHttp.Me); // revoked session
        await AuthHttp.BearerClient(factory, "bad." + secrets["body junk"] + ".token").GetAsync(AuthHttp.Me);
        // locked-out path
        for (var i = 0; i < 6; i++) await anonymous.PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = secrets["wrong password"] });
        await anonymous.PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = user.Password });

        foreach (var s in await AuthHttp.SessionsOfAsync(fx, user.Id))
        {
            secrets["raw sid " + s.Id.ToString("N")] = s.Id.ToString("D"); // P3R F2: logs carry SessionIdLogHash.Short(sid) only
            secrets["raw sid (N) " + s.Id.ToString("N")] = s.Id.ToString("N");
        }

        var entries = logs.Entries;
        Assert.True(entries.Count > 50, "expected plenty of trace output, got " + entries.Count);
        Assert.Contains(entries, e => e.Contains("Security event LoginSucceeded"));
        Assert.Contains(entries, e => e.Contains("Security event RefreshTokenReuseDetected"));
        Assert.Contains(entries, e => e.Contains("Security event LoginFailedInvalidCredentials"));
        Assert.Contains(entries, e => e.Contains("Security event AccountLockedOut"));

        var leaks = new List<string>();
        foreach (var (what, secret) in secrets)
        {
            foreach (var entry in entries)
            {
                if (entry.Contains(secret, StringComparison.OrdinalIgnoreCase)) leaks.Add($"{what}: {entry[..Math.Min(entry.Length, 200)]}");
                // URL-encoded variants of the cookie / tokens
                if (entry.Contains(Uri.EscapeDataString(secret), StringComparison.OrdinalIgnoreCase)) leaks.Add($"{what} (escaped): {entry[..Math.Min(entry.Length, 200)]}");
            }
        }

        // Header names that carry credentials must not appear with values either.
        foreach (var entry in entries)
        {
            Assert.DoesNotContain("Bearer eyJ", entry);
            Assert.DoesNotContain(AuthConstants.CookieName + "=", entry);
            Assert.DoesNotContain("X-XSRF-TOKEN:", entry, StringComparison.OrdinalIgnoreCase);
        }

        Assert.True(leaks.Count == 0, "secrets found in logs:" + Environment.NewLine + string.Join(Environment.NewLine, leaks));
    }

    [Fact]
    public async Task Unhandled_exceptions_are_logged_without_request_bodies()
    {
        var logs = new CapturingLoggerProvider();
        var junk = "junk-" + Guid.NewGuid().ToString("N");
        await using var factory = new ApiFactory(fx, "Production")
        {
            Logs = logs,
            ExtraServices = s => s.AddScoped<IAuthSessionStore, ThrowingStore>(),
        };

        var response = await ApiFixture.NewClient(factory).PostJsonAsync(AuthHttp.Revoke, new { refreshToken = "A" + new string('b', 42) });

        await ProblemAssert.ProblemAsync(response, HttpStatusCode.InternalServerError, "INTERNAL_ERROR");
        Assert.Contains(logs.Entries, e => e.Contains("Critical") || e.Contains("Error"));
        Assert.DoesNotContain(logs.Entries, e => e.Contains("A" + new string('b', 42)));
        Assert.DoesNotContain(logs.Entries, e => e.Contains(junk));
    }

    private sealed class ThrowingStore : IAuthSessionStore
    {
        private static Exception Boom() => new InvalidOperationException("store unavailable");
        public Task<Guid> CreateSessionAsync(NewAuthSession session, CancellationToken cancellationToken = default) => throw Boom();
        public Task<ValidatedSession?> ValidateSessionAsync(Guid sessionId, DateTimeOffset now, CancellationToken cancellationToken = default) => throw Boom();
        public Task TouchSessionAsync(Guid sessionId, DateTimeOffset now, DateTimeOffset? newIdleExpiresAt, CancellationToken cancellationToken = default) => throw Boom();
        public Task<IssuedRefreshToken> IssueRefreshTokenAsync(Guid sessionId, DateTimeOffset issuedAt, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) => throw Boom();
        public Task<RefreshRotationResult> RotateRefreshTokenAsync(RotateRefreshTokenRequest request, CancellationToken cancellationToken = default) => throw Boom();
        public Task<RevokedSessionInfo?> RevokeSessionByRefreshTokenAsync(string refreshToken, SessionRevocationReason reason, DateTimeOffset now, CancellationToken cancellationToken = default) => throw Boom();
        public Task<bool> RevokeSessionAsync(Guid sessionId, SessionRevocationReason reason, Guid? revokedByUserId, DateTimeOffset now, CancellationToken cancellationToken = default) => throw Boom();
        public Task<int> RevokeAllSessionsOfUserAsync(Guid userId, SessionRevocationReason reason, Guid? revokedByUserId, DateTimeOffset now, CancellationToken cancellationToken = default) => throw Boom();
    }
}
