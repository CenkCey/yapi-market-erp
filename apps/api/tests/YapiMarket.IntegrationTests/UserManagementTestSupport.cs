using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Audit;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

/// <summary>A signed-in caller: a user and a client that is authenticated by bearer token (no <see cref="Xsrf"/>) or by session cookie.</summary>
public sealed record Actor(TestUser User, HttpClient Client, string? Xsrf, MobileSession? Mobile = null, WebSession? Web = null)
{
    public bool IsCookie => Xsrf is not null;
}

/// <summary>Shared helpers of the ADR-055 S2 user-management tests (one throwaway database per test class).</summary>
public sealed class UserTestKit(ApiFixture fx)
{
    public const string Users = "/api/v1/users";
    public const string Password = "/api/v1/auth/password";

    public ApiFixture Fx => fx;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task<Actor> BearerAsync(params string[] roles) => await BearerAsync(await fx.CreateUserAsync(roles));

    public async Task<Actor> BearerAsync(TestUser user, ApiFactory? factory = null)
    {
        var s = await fx.SignInMobileAsync(user, factory);
        return new Actor(user, AuthHttp.BearerClient(factory ?? fx.Factory, s.AccessToken), null, Mobile: s);
    }

    public async Task<Actor> CookieAsync(params string[] roles) => await CookieAsync(await fx.CreateUserAsync(roles));

    public async Task<Actor> CookieAsync(TestUser user, ApiFactory? factory = null)
    {
        var w = await fx.SignInWebAsync(user, factory);
        return new Actor(user, w.Client, w.Xsrf, Web: w);
    }

    public static HttpRequestMessage Req(HttpMethod method, string path, object? body = null, string? ifMatch = null, string? xsrf = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (xsrf is not null) request.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", xsrf);
        return request;
    }

    public static Task<HttpResponseMessage> SendAsync(Actor actor, HttpMethod method, string path, object? body = null, string? ifMatch = null) =>
        actor.Client.SendAsync(Req(method, path, body, ifMatch, actor.Xsrf), Ct);

    public static async Task<JsonElement> BodyAsync(HttpResponseMessage response) => (await ApiFixture.JsonAsync(response)).RootElement.Clone();

    public static string NewName(string prefix = "n") => prefix + Guid.NewGuid().ToString("N")[..12];

    public static string NewPassword() => "Init-" + Guid.NewGuid().ToString("N");

    public sealed record Created(Guid Id, TestUser User, string ETag);

    /// <summary>createUser through the API as <paramref name="manager"/>; the new user carries <c>mustChangePassword</c> = true.</summary>
    public async Task<Created> CreateViaApiAsync(Actor manager, string[] roles, string? userName = null, string? password = null)
    {
        userName ??= NewName();
        password ??= NewPassword();
        var response = await SendAsync(manager, HttpMethod.Post, Users, new { userName, displayName = "Test " + userName, roles, initialPassword = password });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await BodyAsync(response);
        var id = body.GetProperty("userId").GetGuid();
        return new Created(id, new TestUser(id, userName.ToLowerInvariant(), password, roles), response.Headers.ETag!.Tag);
    }

    public static async Task<string> ETagAsync(Actor manager, Guid userId)
    {
        var response = await SendAsync(manager, HttpMethod.Get, $"{Users}/{userId:D}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag!.Tag;
    }

    public async Task<List<(string EventType, Guid? Actor, string Changes)>> AuditAsync(Guid userId)
    {
        await using var db = fx.Db.CreateContext();
        var id = userId.ToString("D");
        var rows = await db.AuditEvents.AsNoTracking().Where(e => e.EntityType == "User" && e.EntityId == id).OrderBy(e => e.Id).ToListAsync(Ct);
        return rows.Select(r => (r.EventType, r.ActorUserId, r.Changes)).ToList();
    }

    public async Task<AppUser> UserRowAsync(Guid userId)
    {
        await using var db = fx.Db.CreateContext();
        return await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId, Ct);
    }

    public async Task<int> ActiveManagerCountAsync()
    {
        await using var db = fx.Db.CreateContext();
        return await (from ur in db.UserRoles join u in db.Users on ur.UserId equals u.Id where ur.RoleId == AppRoles.ManagerId && u.IsActive select ur.UserId).CountAsync(Ct);
    }

    /// <summary>Makes <paramref name="keep"/> the only ACTIVE managers by a direct database change (sessions are not touched).</summary>
    public async Task IsolateManagersAsync(params Guid[] keep)
    {
        await using var db = fx.Db.CreateContext();
        var others = await (from ur in db.UserRoles join u in db.Users on ur.UserId equals u.Id
                            where ur.RoleId == AppRoles.ManagerId && u.IsActive && !keep.Contains(u.Id) select u.Id).ToListAsync(Ct);
        await db.Users.Where(u => others.Contains(u.Id)).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false), Ct);
    }

    public async Task<string[]> RolesOfAsync(Guid userId)
    {
        await using var db = fx.Db.CreateContext();
        return (await (from ur in db.UserRoles join r in db.Roles on ur.RoleId equals r.Id where ur.UserId == userId select r.Name!).ToListAsync(Ct))
            .Order(StringComparer.Ordinal).ToArray();
    }

    public async Task<HttpResponseMessage> MeAsync(HttpClient client) => await client.GetAsync(AuthHttp.Me, Ct);
}

/// <summary>An audit port that fails after the command has staged its writes: the command must roll back completely (ADR-055).</summary>
public sealed class ThrowingAuditLog : IAuditLog
{
    public void Append(AuditEventType type, string entityType, string entityId, IReadOnlyList<AuditChange> changes, Guid? actorUserId) =>
        throw new InvalidOperationException("forced audit failure");
}
