using YapiMarket.Application.Auth;

namespace YapiMarket.UnitTests.Auth;

public class IssueTokensTests
{
    private const string Password = "correct horse battery staple";

    [Fact]
    public async Task Success_creates_mobile_session_and_returns_both_tokens()
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password, true, AuthRoles.Shelf);

        var result = await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password, "Ayşe's iPhone", "203.0.113.7"), AuthWorld.Ct);

        var tokens = Assert.IsType<IssueTokensResult.Succeeded>(result).Tokens;
        var row = Assert.Single(w.Store.Sessions.Values);
        Assert.Equal(row.Id, tokens.SessionId);
        Assert.Equal(AuthChannel.Mobile, row.Channel);
        Assert.Equal("Ayşe's iPhone", row.DeviceLabel);
        Assert.Equal("203.0.113.7", row.CreatedIp);
        Assert.Equal(w.Now.AddDays(7), row.IdleExpiresAt);
        Assert.Equal(w.Now.AddDays(30), row.AbsoluteExpiresAt);

        var (userId, sessionId, issuedAt) = Assert.Single(w.AccessTokens.Calls);
        Assert.Equal((user.UserId, row.Id, w.Now), (userId, sessionId, issuedAt));
        Assert.Equal(w.Now.AddMinutes(15), tokens.AccessTokenExpiresAt);
        Assert.False(string.IsNullOrEmpty(tokens.AccessToken));

        var token = Assert.Single(w.Store.Tokens);
        Assert.Equal(row.Id, token.SessionId);
        Assert.Equal(w.Now.AddDays(7), token.ExpiresAt);
        Assert.Equal(w.Now.AddDays(7), tokens.RefreshTokenExpiresAt);
        Assert.False(string.IsNullOrEmpty(tokens.RefreshToken));

        Assert.Equal(new[] { "Shelf" }, tokens.User.Roles);
        Assert.Equal(new[] { "Catalog.Read", "Replenishment.Edit", "Replenishment.Receive", "Stock.Count.Shelf", "Stock.Read", "Support.Submit" }, tokens.User.Permissions);

        var ev = Assert.Single(w.Events.Events);
        Assert.Equal((SecurityEventType.LoginSucceeded, AuthChannel.Mobile), (ev.Type, ev.Channel));
    }

    [Fact]
    public async Task Device_label_is_optional()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);

        await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password), AuthWorld.Ct);

        Assert.Null(Assert.Single(w.Store.Sessions.Values).DeviceLabel);
    }

    [Fact]
    public async Task User_name_is_lower_cased()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);

        var result = await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("Ayse.KAYA", Password), AuthWorld.Ct);

        Assert.IsType<IssueTokensResult.Succeeded>(result);
        Assert.Equal("ayse.kaya", Assert.Single(w.Authenticator.ReceivedUserNames));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("wrong")]
    [InlineData("locked")]
    public async Task Invalid_credentials_create_nothing(string scenario)
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password);
        if (scenario == "locked")
        {
            w.Authenticator.Lock(user.UserId);
        }

        var command = new IssueTokensCommand(scenario == "unknown" ? "nobody" : "ayse.kaya", scenario == "wrong" ? "nope" : Password);

        var result = await w.IssueTokens.ExecuteAsync(command, AuthWorld.Ct);

        Assert.Equal(new IssueTokensResult.InvalidCredentials(), result);
        Assert.Empty(w.Store.Sessions);
        Assert.Empty(w.Store.Tokens);
        Assert.Empty(w.AccessTokens.Calls);
        Assert.Equal(SecurityEventType.LoginFailedInvalidCredentials, Assert.Single(w.Events.Events).Type);
    }

    [Fact]
    public async Task Disabled_account_with_correct_password_is_account_disabled_and_creates_nothing()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password, isActive: false);

        var result = await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password), AuthWorld.Ct);

        Assert.Equal(new IssueTokensResult.AccountDisabled(), result);
        Assert.Empty(w.Store.Sessions);
        Assert.Empty(w.Store.Tokens);
        Assert.Equal(SecurityEventType.LoginFailedAccountDisabled, Assert.Single(w.Events.Events).Type);
    }

    [Fact]
    public async Task Port_returning_success_for_inactive_user_fails_closed()
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password, isActive: false);
        w.Authenticator.ForcedVerification = () => new CredentialVerification.Success(user);

        var result = await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password), AuthWorld.Ct);

        Assert.IsType<IssueTokensResult.AccountDisabled>(result);
        Assert.Empty(w.Store.Sessions);
    }

    [Fact]
    public async Task Second_device_gets_its_own_session_and_the_first_stays_valid()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);

        var a = Assert.IsType<IssueTokensResult.Succeeded>(await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password, "phone"), AuthWorld.Ct)).Tokens;
        var b = Assert.IsType<IssueTokensResult.Succeeded>(await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password, "tablet"), AuthWorld.Ct)).Tokens;

        Assert.NotEqual(a.SessionId, b.SessionId);
        Assert.NotEqual(a.RefreshToken, b.RefreshToken);
        Assert.False(w.Store.IsRevoked(a.SessionId));
        Assert.False(w.Store.IsRevoked(b.SessionId));
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad\nlabel")]
    [InlineData("bad\u0007label")]
    public async Task Invalid_device_label_is_a_programming_error(string label)
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);

        await Assert.ThrowsAsync<ArgumentException>(() => w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password, label), AuthWorld.Ct));

        Assert.Empty(w.Authenticator.ReceivedUserNames); // rejected before the password is touched
        Assert.Empty(w.Store.Sessions);
    }

    [Fact]
    public async Task Device_label_of_exactly_100_characters_is_accepted_and_101_is_not()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);

        var ok = await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password, new string('x', 100)), AuthWorld.Ct);

        Assert.IsType<IssueTokensResult.Succeeded>(ok);
        await Assert.ThrowsAsync<ArgumentException>(() => w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password, new string('x', 101)), AuthWorld.Ct));
    }
}
