using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Audit;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.UserTestKit;

namespace YapiMarket.IntegrationTests;

/// <summary>ADR-055 S2 review fixes: AdminVersion ETag, SameAsCurrent, stamp guard, self reset, gate path variants. Own fixture = own database.</summary>
[Trait("Category", "LocalDb")]
public class UserManagementReviewTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private readonly UserTestKit _k = new(fx);

    [Fact]
    public async Task The_user_etag_is_not_changed_by_logins_or_failed_logins_but_by_every_admin_write()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var user = await fx.CreateUserAsync([AuthRoles.Sales]);
        var path = $"{Users}/{user.Id:D}";
        var tag = await ETagAsync(manager, user.Id);

        for (var i = 0; i < 5; i++) await fx.Anonymous().PostJsonAsync(AuthHttp.Tokens, new { userName = user.UserName, password = "wrong-" + i }); // locks the account
        Assert.NotNull((await _k.UserRowAsync(user.Id)).LockoutEnd);
        Assert.Equal(tag, await ETagAsync(manager, user.Id));
        await using (var db = fx.Db.CreateContext())
        {
            await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.LockoutEnd, (DateTimeOffset?)null).SetProperty(x => x.AccessFailedCount, 0), Ct);
        }

        _ = await fx.SignInMobileAsync(user); // a successful login (counter reset) keeps the tag too
        Assert.Equal(tag, await ETagAsync(manager, user.Id));

        var seen = new HashSet<string> { tag };
        async Task Bumped(Task<HttpResponseMessage> call)
        {
            Assert.True((await call).IsSuccessStatusCode);
            Assert.True(seen.Add(await ETagAsync(manager, user.Id)), "the ETag did not change after an administrative write");
        }

        await Bumped(SendAsync(manager, HttpMethod.Put, path, new { displayName = "Bump " + Guid.NewGuid().ToString("N")[..6] }, tag));
        await Bumped(SendAsync(manager, HttpMethod.Put, path + "/roles", new { roles = new[] { "Shelf" } }, await ETagAsync(manager, user.Id)));
        await Bumped(SendAsync(manager, HttpMethod.Post, path + "/reset-password", new { newPassword = "Etag-Reset-Pw-2026" }));
        await Bumped(SendAsync(manager, HttpMethod.Post, path + "/revoke-sessions"));
        await Bumped(SendAsync(manager, HttpMethod.Post, path + "/deactivate", ifMatch: await ETagAsync(manager, user.Id)));
        await Bumped(SendAsync(manager, HttpMethod.Post, path + "/reactivate", ifMatch: await ETagAsync(manager, user.Id)));
    }

    [Fact]
    public async Task ChangeOwnPassword_bumps_the_etag_and_revokeUserSessions_rotates_the_stamp()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var user = await fx.CreateUserAsync([AuthRoles.Sales]);
        var self = await _k.BearerAsync(user);
        var tag = await ETagAsync(manager, user.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(self, HttpMethod.Post, Password, new { currentPassword = user.Password, newPassword = "Own-Etag-Pw-2026-x" })).StatusCode);
        Assert.NotEqual(tag, await ETagAsync(manager, user.Id));

        var stamp = (await _k.UserRowAsync(user.Id)).SecurityStamp;
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(manager, HttpMethod.Post, $"{Users}/{user.Id:D}/revoke-sessions")).StatusCode);
        Assert.NotEqual(stamp, (await _k.UserRowAsync(user.Id)).SecurityStamp);
    }

    [Fact]
    public async Task ChangeOwnPassword_rejects_the_same_password_as_SameAsCurrent_and_changes_nothing()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Sales], password: "Same-Password-2026-x");
        var actor = await _k.BearerAsync(user);
        var response = await SendAsync(actor, HttpMethod.Post, Password, new { currentPassword = user.Password, newPassword = user.Password });
        var problem = await ProblemAssert.ProblemAsync(response, HttpStatusCode.BadRequest, "PASSWORD_REJECTED");
        Assert.Equal(["SameAsCurrent"], problem.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).ToArray());
        Assert.Empty(await _k.AuditAsync(user.Id));
        Assert.Equal(HttpStatusCode.OK, (await actor.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);
    }

    private sealed class RotatingAuthenticator(IUserAuthenticator inner, Func<Task> afterVerify) : IUserAuthenticator
    {
        public async Task<CredentialVerification> VerifyCredentialsAsync(string userName, string password, CancellationToken cancellationToken = default)
        {
            var result = await inner.VerifyCredentialsAsync(userName, password, cancellationToken);
            await afterVerify();
            return result;
        }

        public Task<AuthUserSnapshot?> GetUserAsync(Guid userId, CancellationToken cancellationToken = default) => inner.GetUserAsync(userId, cancellationToken);
    }

    [Fact]
    public async Task ChangeOwnPassword_whose_stamp_moved_after_the_password_check_is_Stale_and_writes_nothing()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Sales]);
        var mobile = await fx.SignInMobileAsync(user);
        await using var scope = fx.Factory.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var service = new UserAdministration(
            sp.GetRequiredService<YapiMarket.Infrastructure.Persistence.YapiMarketDbContext>(),
            sp.GetRequiredService<Microsoft.AspNetCore.Identity.IPasswordHasher<AppUser>>(),
            sp.GetRequiredService<IAuditLog>(),
            new RotatingAuthenticator(sp.GetRequiredService<IUserAuthenticator>(), async () =>
            {
                await using var db = fx.Db.CreateContext(); // a reset or deactivation commits right after the check
                await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, Guid.NewGuid().ToString("N")), Ct);
            }),
            sp.GetRequiredService<TimeProvider>());
        var before = await _k.UserRowAsync(user.Id);

        var result = await service.ChangeOwnPasswordAsync(user.Id, mobile.SessionId, user.UserName, user.Password, "Stale-Guard-Pw-2026", Ct);

        Assert.Equal(ChangeOwnPasswordOutcome.Stale, result.Outcome);
        var after = await _k.UserRowAsync(user.Id);
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Equal(before.AdminVersion, after.AdminVersion);
        Assert.Empty(await _k.AuditAsync(user.Id));
    }

    [Fact]
    public async Task A_manager_cannot_reset_their_own_password()
    {
        var manager = await _k.BearerAsync(AuthRoles.Manager);
        var before = await _k.UserRowAsync(manager.User.Id);
        await ProblemAssert.ValidationAsync(await SendAsync(manager, HttpMethod.Post, $"{Users}/{manager.User.Id:D}/reset-password", new { newPassword = "Self-Reset-Pw-2026" }), "userId");
        var after = await _k.UserRowAsync(manager.User.Id);
        Assert.Equal(before.PasswordHash, after.PasswordHash);
        Assert.Empty(await _k.AuditAsync(manager.User.Id));
        Assert.Equal(HttpStatusCode.OK, (await manager.Client.GetAsync(AuthHttp.Me, Ct)).StatusCode);
    }

    [Fact]
    public async Task The_gate_allowlist_ignores_case_and_a_trailing_slash_and_does_not_open_look_alike_paths()
    {
        var admin = await _k.BearerAsync(AuthRoles.Manager);
        var created = await _k.CreateViaApiAsync(admin, [AuthRoles.Warehouse]);
        var actor = await _k.BearerAsync(created.User);

        foreach (var open in new[] { "/API/V1/AUTH/ME", "/api/v1/auth/me/", "/api/v1/Auth/Me" })
        {
            Assert.Equal(HttpStatusCode.OK, (await actor.Client.GetAsync(open, Ct)).StatusCode);
        }

        foreach (var closed in new[] { "/api/v1/auth/me/x", "/api/v1/auth/mex", "/api/v1/auth/password/x", "/api/v1/units/" })
        {
            await ProblemAssert.ProblemAsync(await actor.Client.GetAsync(closed, Ct), HttpStatusCode.Forbidden, "PASSWORD_CHANGE_REQUIRED");
        }

        // the anonymous credential operations are never gated, even with the bearer of a flagged user attached
        Assert.Equal(HttpStatusCode.NoContent, (await actor.Client.GetAsync("/api/v1/auth/csrf", Ct)).StatusCode);
        var login = await actor.Client.PostJsonAsync(AuthHttp.Login, new { userName = "nobody", password = "x" }, "token");
        Assert.NotEqual("PASSWORD_CHANGE_REQUIRED", await AuthHttp.CodeOfAsync(login));
        var token = await actor.Client.PostJsonAsync(AuthHttp.Tokens, new { userName = "nobody", password = "x" });
        Assert.Equal("INVALID_CREDENTIALS", await AuthHttp.CodeOfAsync(token));
    }
}
