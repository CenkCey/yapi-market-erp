using YapiMarket.Application.Auth;

namespace YapiMarket.UnitTests.Auth;

public class RevokeAndLogoutTests
{
    private const string Password = "correct horse battery staple";

    private static async Task<(AuthWorld World, TokenIssue Tokens, AuthUserSnapshot User)> MobileSignedInAsync()
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password);
        var tokens = Assert.IsType<IssueTokensResult.Succeeded>(
            await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password), AuthWorld.Ct)).Tokens;
        w.Events.Events.Clear();
        return (w, tokens, user);
    }

    [Fact]
    public async Task Revoke_with_a_valid_token_revokes_the_session_and_the_token_stops_working()
    {
        var (w, tokens, user) = await MobileSignedInAsync();

        await w.RevokeToken.ExecuteAsync(tokens.RefreshToken, "203.0.113.7", AuthWorld.Ct);

        var session = w.Store.Sessions[tokens.SessionId];
        Assert.Equal(SessionRevocationReason.Logout, session.RevokedReason);
        Assert.Null(await w.Store.ValidateSessionAsync(tokens.SessionId, w.Now, AuthWorld.Ct));
        Assert.IsType<RefreshTokensResult.RefreshTokenInvalid>(await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(tokens.RefreshToken), AuthWorld.Ct));
        var ev = Assert.Single(w.Events.Of(SecurityEventType.SessionRevoked));
        Assert.Equal((user.UserId, tokens.SessionId, SessionRevocationReason.Logout), (ev.UserId, ev.SessionId, ev.RevocationReason));
    }

    [Fact]
    public async Task Revoke_with_an_already_consumed_token_still_revokes_the_session()
    {
        var (w, tokens, _) = await MobileSignedInAsync();
        var next = Assert.IsType<RefreshTokensResult.Succeeded>(await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(tokens.RefreshToken), AuthWorld.Ct)).Tokens;

        await w.RevokeToken.ExecuteAsync(tokens.RefreshToken, null, AuthWorld.Ct); // the OLD, consumed token

        Assert.Equal(SessionRevocationReason.Logout, w.Store.Sessions[tokens.SessionId].RevokedReason);
        Assert.IsType<RefreshTokensResult.RefreshTokenInvalid>(await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(next.RefreshToken), AuthWorld.Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task Revoke_with_unknown_or_malformed_tokens_completes_silently_and_changes_nothing(string token)
    {
        var (w, tokens, _) = await MobileSignedInAsync();

        await w.RevokeToken.ExecuteAsync(token, null, AuthWorld.Ct); // must not throw

        Assert.False(w.Store.IsRevoked(tokens.SessionId));
        Assert.Empty(w.Events.Events);
    }

    [Fact]
    public async Task Revoke_twice_and_revoke_of_a_revoked_session_are_silent()
    {
        var (w, tokens, _) = await MobileSignedInAsync();
        await w.RevokeToken.ExecuteAsync(tokens.RefreshToken, null, AuthWorld.Ct);
        w.Time.Advance(TimeSpan.FromMinutes(5));
        var firstRevokedAt = w.Store.Sessions[tokens.SessionId].RevokedAt;

        await w.RevokeToken.ExecuteAsync(tokens.RefreshToken, null, AuthWorld.Ct);

        Assert.Equal(firstRevokedAt, w.Store.Sessions[tokens.SessionId].RevokedAt); // first reason/time wins
        Assert.Single(w.Events.Of(SecurityEventType.SessionRevoked));
    }

    [Fact]
    public async Task Revoke_of_an_expired_token_whose_session_is_still_active_revokes_the_session()
    {
        var (w, tokens, _) = await MobileSignedInAsync();
        w.Time.Advance(TimeSpan.FromDays(8));

        await w.RevokeToken.ExecuteAsync(tokens.RefreshToken, null, AuthWorld.Ct);

        Assert.True(w.Store.IsRevoked(tokens.SessionId));
    }

    [Fact]
    public async Task Logout_revokes_the_web_session_with_reason_logout_and_records_the_user()
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password);
        var login = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct));
        w.Events.Events.Clear();
        w.Time.Advance(TimeSpan.FromMinutes(10));

        await w.Logout.ExecuteAsync(login.SessionId, user.UserId, "203.0.113.7", AuthWorld.Ct);

        var row = w.Store.Sessions[login.SessionId];
        Assert.Equal(SessionRevocationReason.Logout, row.RevokedReason);
        Assert.Equal(user.UserId, row.RevokedBy);
        Assert.Equal(w.Now, row.RevokedAt);
        Assert.Null(await w.SessionValidator.ValidateAsync(login.SessionId, AuthWorld.Ct));
        var ev = Assert.Single(w.Events.Events);
        Assert.Equal((SecurityEventType.SessionRevoked, AuthChannel.Web, SessionRevocationReason.Logout), (ev.Type, ev.Channel, ev.RevocationReason));
    }

    [Fact]
    public async Task Logout_is_idempotent_and_ignores_unknown_sessions()
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password);
        var login = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct));
        w.Events.Events.Clear();

        await w.Logout.ExecuteAsync(login.SessionId, user.UserId, null, AuthWorld.Ct);
        await w.Logout.ExecuteAsync(login.SessionId, user.UserId, null, AuthWorld.Ct);
        await w.Logout.ExecuteAsync(Guid.NewGuid(), user.UserId, null, AuthWorld.Ct);

        Assert.Single(w.Events.Events);
    }
}
