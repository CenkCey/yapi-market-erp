using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;

namespace YapiMarket.IntegrationTests.Support;

/// <summary>Small helpers shared by the auth integration tests.</summary>
public static class AuthHttp
{
    public const string Tokens = "/api/v1/auth/token";
    public const string Refresh = "/api/v1/auth/token/refresh";
    public const string Revoke = "/api/v1/auth/token/revoke";
    public const string Login = "/api/v1/auth/login";
    public const string Logout = "/api/v1/auth/logout";
    public const string Me = "/api/v1/auth/me";
    public const string Csrf = "/api/v1/auth/csrf";

    public static Task<HttpResponseMessage> PostJsonAsync(this HttpClient client, string path, object body, string? xsrf = null, string? remoteIp = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (xsrf is not null) request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", xsrf);
        if (remoteIp is not null) request.Headers.TryAddWithoutValidation(TestRemoteAddressStartupFilter.Header, remoteIp);
        return client.SendAsync(request);
    }

    public static Task<HttpResponseMessage> PostRawAsync(
        this HttpClient client, string path, string? body, string? contentType, string? xsrf = null, string? remoteIp = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8);
            request.Content.Headers.Remove("Content-Type");
            if (contentType is not null) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        if (xsrf is not null) request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", xsrf);
        if (remoteIp is not null) request.Headers.TryAddWithoutValidation(TestRemoteAddressStartupFilter.Header, remoteIp);
        return client.SendAsync(request);
    }

    public static Task<HttpResponseMessage> PostWithXsrfAsync(this HttpClient client, string path, string? xsrf)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (xsrf is not null) request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", xsrf);
        return client.SendAsync(request);
    }

    /// <summary>Client without a cookie jar that sends exactly the given session cookie (or none).</summary>
    public static HttpClient RawCookieClient(ApiFactory factory, string? sessionCookie, string? xsrfCookie = null)
    {
        var client = ApiFixture.NewClient(factory, handleCookies: false);
        var parts = new List<string>();
        if (sessionCookie is not null) parts.Add($"{YapiMarket.Api.Auth.AuthConstants.CookieName}={sessionCookie}");
        if (xsrfCookie is not null) parts.Add($"{YapiMarket.Api.Auth.AuthConstants.XsrfCookieName}={xsrfCookie}");
        if (parts.Count > 0) client.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", string.Join("; ", parts));
        return client;
    }

    public static HttpClient BearerClient(ApiFactory factory, string accessToken)
    {
        var client = ApiFixture.NewClient(factory, handleCookies: false);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
        return client;
    }

    /// <summary>The problem document without the per-request traceId, for "identical body" comparisons.</summary>
    public static async Task<string> StableProblemAsync(HttpResponseMessage response)
    {
        var root = (await ApiFixture.JsonAsync(response)).RootElement;
        var members = root.EnumerateObject().Where(p => p.Name != "traceId").Select(p => $"{p.Name}={p.Value}");
        return string.Join("|", members);
    }

    public static async Task<string> CodeOfAsync(HttpResponseMessage response) =>
        (await ApiFixture.JsonAsync(response)).RootElement.GetProperty("code").GetString()!;

    // ---------- database observation / manipulation (the test database only) ----------

    public static async Task<AuthSession> SessionAsync(ApiFixture fx, Guid sessionId)
    {
        await using var db = fx.Db.CreateContext();
        return await db.AuthSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
    }

    public static async Task<List<AuthSession>> SessionsOfAsync(ApiFixture fx, Guid userId)
    {
        await using var db = fx.Db.CreateContext();
        return await db.AuthSessions.AsNoTracking().Where(s => s.UserId == userId).OrderBy(s => s.CreatedAt).ToListAsync();
    }

    public static async Task SetActiveAsync(ApiFixture fx, Guid userId, bool active)
    {
        await using var db = fx.Db.CreateContext();
        await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, active));
    }

    public static async Task SetRolesAsync(ApiFixture fx, Guid userId, params string[] roles)
    {
        await using var db = fx.Db.CreateContext();
        await db.UserRoles.Where(r => r.UserId == userId).ExecuteDeleteAsync();
        foreach (var role in roles)
        {
            var id = AppRoles.All.Single(r => r.Name == role).Id;
            db.UserRoles.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = id });
        }

        await db.SaveChangesAsync();
    }

    /// <summary>What a future administrator action (deactivate user) does: revoke every active session of the user through the real store.</summary>
    public static async Task<int> RevokeAllAsync(ApiFactory factory, Guid userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IAuthSessionStore>();
        return await store.RevokeAllSessionsOfUserAsync(userId, YapiMarket.Application.Auth.SessionRevocationReason.UserDeactivated, null, DateTimeOffset.UtcNow);
    }

    public static byte[] Sha256(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

/// <summary>
/// Wraps the real Identity hasher and records every verification (which stored hash was compared) so tests can prove that the
/// hasher runs in the locked and unknown-user branches and does NOT touch the stored hash while locked (ADR-038 N1).
/// </summary>
public sealed class SpyPasswordHasher(IPasswordHasher<AppUser> inner) : IPasswordHasher<AppUser>
{
    private readonly object _gate = new();

    public List<string> VerifiedHashes { get; } = [];

    public int HashCalls { get; private set; }

    public void Reset()
    {
        lock (_gate)
        {
            VerifiedHashes.Clear();
            HashCalls = 0;
        }
    }

    public string HashPassword(AppUser user, string password)
    {
        lock (_gate) HashCalls++;
        return inner.HashPassword(user, password);
    }

    public PasswordVerificationResult VerifyHashedPassword(AppUser user, string hashedPassword, string providedPassword)
    {
        lock (_gate) VerifiedHashes.Add(hashedPassword);
        return inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
    }
}
