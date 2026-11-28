using YapiMarket.Application.Auth;

namespace YapiMarket.UnitTests.Auth;

public class RefreshTokensTests
{
    private const string Password = "correct horse battery staple";

    private static async Task<(AuthWorld World, TokenIssue First, AuthUserSnapshot User)> SignedInAsync()
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password, true, AuthRoles.Warehouse);
        var first = Assert.IsType<IssueTokensResult.Succeeded>(
            await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password, "phone"), AuthWorld.Ct)).Tokens;
        w.Events.Events.Clear();
        return (w, first, user);
    }

    [Fact]
    public async Task Rotation_returns_new_access_and_refresh_tokens_and_consumes_the_old_one()
    {
        var (w, first, user) = await SignedInAsync();
        w.Time.Advance(TimeSpan.FromMinutes(14));

        var result = await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(first.RefreshToken), AuthWorld.Ct);

        var next = Assert.IsType<RefreshTokensResult.Succeeded>(result).Tokens;
        Assert.Equal(first.SessionId, next.SessionId);
        Assert.NotEqual(first.RefreshToken, next.RefreshToken);
        Assert.NotEqual(first.AccessToken, next.AccessToken);
        Assert.Equal(w.Now.AddMinutes(15), next.AccessTokenExpiresAt);
        Assert.Equal(w.Now.AddDays(7), next.RefreshTokenExpiresAt);
        Assert.Equal(user.UserId, next.User.UserId);
        Assert.Equal(new[] { "Warehouse" }, next.User.Roles);
        Assert.Equal(2, w.Store.Tokens.Count);
        Assert.NotNull(w.Store.Tokens[0].ConsumedAt);
        Assert.Equal(w.Store.Tokens[1].Id, w.Store.Tokens[0].ReplacedById);
        Assert.Equal(w.Now.AddDays(7), w.Store.Sessions[first.SessionId].IdleExpiresAt);

        var ev = Assert.Single(w.Events.Events);
        Assert.Equal(SecurityEventType.TokenRefreshed, ev.Type);
        Assert.Equal(first.SessionId, ev.SessionId);
        Assert.Equal(7 * 24 * 3600, (int)(w.Store.RotateRequests[0].RefreshIdleLifetime.TotalSeconds));
    }

    [Fact]
    public async Task Refresh_expiry_is_the_minimum_of_seven_days_and_the_absolute_cap()
    {
        var (w, first, _) = await SignedInAsync();
        var created = w.Now;
        var token = first.RefreshToken;

        // Days 6, 12, 18: each rotation is 7 days from now (the day-30 cap is not yet in reach).
        for (var day = 6; day <= 18; day += 6)
        {
            w.Time.Advance(TimeSpan.FromDays(6));
            var step = Assert.IsType<RefreshTokensResult.Succeeded>(await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(token), AuthWorld.Ct)).Tokens;
            Assert.Equal(created.AddDays(day + 7), step.RefreshTokenExpiresAt);
            token = step.RefreshToken;
        }

        // Day 24: now + 7 d would be day 31, but the session cap is day 30.
        w.Time.Advance(TimeSpan.FromDays(6));
        var capped = Assert.IsType<RefreshTokensResult.Succeeded>(await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(token), AuthWorld.Ct)).Tokens;
        Assert.Equal(created.AddDays(30), capped.RefreshTokenExpiresAt);
        Assert.Equal(created.AddDays(30), w.Store.Sessions[first.SessionId].IdleExpiresAt);

        // Day 29: still capped at day 30, never beyond.
        w.Time.Advance(TimeSpan.FromDays(5));
        var lastTokens = Assert.IsType<RefreshTokensResult.Succeeded>(await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(capped.RefreshToken), AuthWorld.Ct)).Tokens;
        Assert.Equal(created.AddDays(30), lastTokens.RefreshTokenExpiresAt);

        // At the cap nothing can be rotated any more.
        w.Time.Advance(TimeSpan.FromDays(1));
        var late = await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(lastTokens.RefreshToken), AuthWorld.Ct);
        Assert.IsType<RefreshTokensResult.RefreshTokenInvalid>(late);
    }

    [Fact]
    public async Task Unknown_token_is_invalid_and_logged_without_the_token()
    {
        var (w, _, _) = await SignedInAsync();

        var result = await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand("A" + new string('b', 42)), AuthWorld.Ct);

        Assert.Equal(new RefreshTokensResult.RefreshTokenInvalid(), result);
        Assert.Empty(w.AccessTokens.Calls.Skip(1));
        Assert.Equal(SecurityEventType.RefreshRejected, Assert.Single(w.Events.Events).Type);
    }

    [Fact]
    public async Task Reuse_of_a_consumed_token_revokes_the_session_and_returns_the_same_answer_as_an_unknown_token()
    {
        var (w, first, user) = await SignedInAsync();
        var second = Assert.IsType<RefreshTokensResult.Succeeded>(await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(first.RefreshToken), AuthWorld.Ct)).Tokens;
        w.Events.Events.Clear();
        w.Time.Advance(TimeSpan.FromMinutes(1));

        var replay = await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(first.RefreshToken, "198.51.100.9"), AuthWorld.Ct);

        Assert.Equal(new RefreshTokensResult.RefreshTokenInvalid(), replay);
        var session = w.Store.Sessions[first.SessionId];
        Assert.Equal(SessionRevocationReason.TokenReuse, session.RevokedReason);
        Assert.Equal(w.Now, session.RevokedAt);
        var ev = Assert.Single(w.Events.Events);
        Assert.Equal(
            new SecurityEvent(SecurityEventType.RefreshTokenReuseDetected, w.Now, user.UserId, first.SessionId, AuthChannel.Mobile, SessionRevocationReason.TokenReuse, "198.51.100.9"),
            ev);

        // The legitimate holder of the newest token is signed out as well (whole family, D5).
        var legit = await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(second.RefreshToken), AuthWorld.Ct);
        Assert.IsType<RefreshTokensResult.RefreshTokenInvalid>(legit);
        Assert.Null(await w.Store.ValidateSessionAsync(first.SessionId, w.Now, AuthWorld.Ct));
        Assert.Single(w.Events.Of(SecurityEventType.RefreshTokenReuseDetected)); // second attempt is a plain rejection
    }

    [Fact]
    public async Task Token_of_a_signed_out_session_is_rejected_but_is_not_reported_as_reuse()
    {
        var (w, first, user) = await SignedInAsync();
        await w.Logout.ExecuteAsync(first.SessionId, user.UserId, null, AuthWorld.Ct);
        w.Events.Events.Clear();

        var result = await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(first.RefreshToken), AuthWorld.Ct);

        Assert.IsType<RefreshTokensResult.RefreshTokenInvalid>(result);
        Assert.Equal(SessionRevocationReason.Logout, w.Store.Sessions[first.SessionId].RevokedReason);
        Assert.Equal(SecurityEventType.RefreshRejected, Assert.Single(w.Events.Events).Type);
    }

    [Fact]
    public async Task Expired_token_is_invalid()
    {
        var (w, first, _) = await SignedInAsync();
        w.Time.Advance(TimeSpan.FromDays(7));

        var result = await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(first.RefreshToken), AuthWorld.Ct);

        Assert.IsType<RefreshTokensResult.RefreshTokenInvalid>(result);
        Assert.False(w.Store.IsRevoked(first.SessionId));
    }

    [Fact]
    public async Task Deactivated_user_cannot_refresh()
    {
        var (w, first, user) = await SignedInAsync();
        w.Directory.Update(user.UserId, isActive: false);

        var result = await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(first.RefreshToken), AuthWorld.Ct);

        Assert.IsType<RefreshTokensResult.RefreshTokenInvalid>(result);
        Assert.Single(w.Store.Tokens); // no replacement token was stored
    }

    [Fact]
    public async Task User_deactivated_right_after_rotation_closes_the_session_and_hands_out_nothing()
    {
        var (w, first, user) = await SignedInAsync();
        w.Authenticator.GetUserOverride = _ => user with { IsActive = false };
        var accessCalls = w.AccessTokens.Calls.Count;

        var result = await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(first.RefreshToken), AuthWorld.Ct);

        Assert.IsType<RefreshTokensResult.RefreshTokenInvalid>(result);
        Assert.Equal(SessionRevocationReason.UserDeactivated, w.Store.Sessions[first.SessionId].RevokedReason);
        Assert.Equal(accessCalls, w.AccessTokens.Calls.Count);
        Assert.Equal(SecurityEventType.RefreshRejected, Assert.Single(w.Events.Events).Type);
    }

    [Fact]
    public async Task User_missing_right_after_rotation_is_treated_like_deactivated()
    {
        var (w, first, _) = await SignedInAsync();
        w.Authenticator.GetUserOverride = _ => null;

        var result = await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(first.RefreshToken), AuthWorld.Ct);

        Assert.IsType<RefreshTokensResult.RefreshTokenInvalid>(result);
        Assert.True(w.Store.IsRevoked(first.SessionId));
    }

    [Fact]
    public async Task Role_changes_are_visible_in_the_refreshed_user()
    {
        var (w, first, user) = await SignedInAsync();
        w.Directory.Update(user.UserId, roles: [AuthRoles.Sales, AuthRoles.Manager]);

        var next = Assert.IsType<RefreshTokensResult.Succeeded>(await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(first.RefreshToken), AuthWorld.Ct)).Tokens;

        Assert.Equal(new[] { "Manager", "Sales" }, next.User.Roles);
    }

    [Fact]
    public async Task Idle_lifetime_passed_to_the_store_comes_from_options()
    {
        var (w, first, _) = await SignedInAsync();
        w.Options.MobileRefreshIdleLifetime = TimeSpan.FromDays(3);

        var next = Assert.IsType<RefreshTokensResult.Succeeded>(await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(first.RefreshToken), AuthWorld.Ct)).Tokens;

        Assert.Equal(TimeSpan.FromDays(3), Assert.Single(w.Store.RotateRequests).RefreshIdleLifetime);
        Assert.Equal(w.Now.AddDays(3), next.RefreshTokenExpiresAt);
    }
}
