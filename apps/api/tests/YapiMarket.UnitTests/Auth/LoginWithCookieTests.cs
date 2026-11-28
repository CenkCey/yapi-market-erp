using YapiMarket.Application.Auth;

namespace YapiMarket.UnitTests.Auth;

// Unit tests with in-memory fakes of the ports. They check the use-case logic, not the security of the real implementation.
public class LoginWithCookieTests
{
    private const string Password = "correct horse battery staple";

    [Fact]
    public async Task Success_creates_web_session_with_8h_idle_and_12h_absolute_and_returns_current_user()
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password, true, AuthRoles.Sales, AuthRoles.Manager, AuthRoles.Sales);

        var result = await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password, null, "203.0.113.7"), AuthWorld.Ct);

        var ok = Assert.IsType<WebLoginResult.Succeeded>(result);
        var row = Assert.Single(w.Store.Sessions.Values);
        Assert.Equal(row.Id, ok.SessionId);
        Assert.Equal(AuthChannel.Web, row.Channel);
        Assert.Equal(user.UserId, row.UserId);
        Assert.Equal(w.Now.AddHours(8), row.IdleExpiresAt);
        Assert.Equal(w.Now.AddHours(12), row.AbsoluteExpiresAt);
        Assert.Equal(w.Now, row.CreatedAt);
        Assert.Equal("203.0.113.7", row.CreatedIp);
        Assert.Null(row.DeviceLabel);
        Assert.Equal(user.UserId, ok.User.UserId);
        Assert.Equal("ayse.kaya", ok.User.UserName);
        Assert.Equal(new[] { "Manager", "Sales" }, ok.User.Roles);
        Assert.Equal(new[] { "Audit.View", "Catalog.Manage", "Catalog.Read", "Discrepancy.Resolve", "GoodsReceipt.Confirm", "OpeningBalance.Post", "PO.CloseShort", "Procurement.Approve", "Replenishment.CancelRemainder", "Replenishment.Edit", "Replenishment.Fulfil", "Replenishment.Receive", "Reports.View", "Sales.Cancel", "Sales.Create", "Stock.Adjust.Approve", "Stock.Count.Shelf", "Stock.Count.Warehouse", "Stock.Read", "Supplier.Manage", "Support.Submit", "Support.ViewAll", "Users.Manage" }, ok.User.Permissions);

        var ev = Assert.Single(w.Events.Events);
        Assert.Equal(SecurityEventType.LoginSucceeded, ev.Type);
        Assert.Equal(user.UserId, ev.UserId);
        Assert.Equal(row.Id, ev.SessionId);
        Assert.Equal(AuthChannel.Web, ev.Channel);
    }

    [Fact]
    public async Task Custom_lifetimes_from_options_are_used()
    {
        var w = new AuthWorld();
        w.Options.WebIdleLifetime = TimeSpan.FromHours(1);
        w.Options.WebAbsoluteLifetime = TimeSpan.FromHours(2);
        w.AddUser("ayse.kaya", Password);

        await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct);

        var row = Assert.Single(w.Store.Sessions.Values);
        Assert.Equal(w.Now.AddHours(1), row.IdleExpiresAt);
        Assert.Equal(w.Now.AddHours(2), row.AbsoluteExpiresAt);
    }

    [Fact]
    public async Task User_name_is_lower_cased_before_it_reaches_the_authenticator()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);

        var result = await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("AYSE.Kaya", Password), AuthWorld.Ct);

        Assert.IsType<WebLoginResult.Succeeded>(result);
        Assert.Equal("ayse.kaya", Assert.Single(w.Authenticator.ReceivedUserNames));
    }

    [Fact]
    public async Task Turkish_dotted_capital_i_is_lower_cased_with_the_invariant_culture()
    {
        var w = new AuthWorld();
        var previous = Thread.CurrentThread.CurrentCulture;
        try
        {
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
            await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ISIK", Password), AuthWorld.Ct);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = previous;
        }

        Assert.Equal("isik", Assert.Single(w.Authenticator.ReceivedUserNames));
    }

    public static TheoryData<string> FailureScenarios => new() { "unknown-user", "wrong-password", "locked-with-correct-password" };

    [Theory]
    [MemberData(nameof(FailureScenarios))]
    public async Task Unknown_user_wrong_password_and_locked_account_are_indistinguishable(string scenario)
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password);
        if (scenario == "locked-with-correct-password")
        {
            w.Authenticator.Lock(user.UserId);
        }

        var command = scenario switch
        {
            "unknown-user" => new WebLoginCommand("nobody", Password, null, "198.51.100.1"),
            "wrong-password" => new WebLoginCommand("ayse.kaya", "not the password", null, "198.51.100.1"),
            _ => new WebLoginCommand("ayse.kaya", Password, null, "198.51.100.1"),
        };

        var result = await w.LoginWithCookie.ExecuteAsync(command, AuthWorld.Ct);

        Assert.Equal(new WebLoginResult.InvalidCredentials(), result);
        Assert.Empty(w.Store.Sessions);
        var ev = Assert.Single(w.Events.Events);
        Assert.Equal(new SecurityEvent(SecurityEventType.LoginFailedInvalidCredentials, w.Now, null, null, AuthChannel.Web, null, "198.51.100.1"), ev);
    }

    [Fact]
    public async Task Correct_password_on_disabled_account_is_account_disabled()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password, isActive: false);

        var result = await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct);

        Assert.Equal(new WebLoginResult.AccountDisabled(), result);
        Assert.Empty(w.Store.Sessions);
        Assert.Equal(SecurityEventType.LoginFailedAccountDisabled, Assert.Single(w.Events.Events).Type);
    }

    [Fact]
    public async Task Wrong_password_on_disabled_account_does_not_reveal_that_it_is_disabled()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password, isActive: false);

        var result = await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", "wrong"), AuthWorld.Ct);

        Assert.Equal(new WebLoginResult.InvalidCredentials(), result);
    }

    [Fact]
    public async Task Port_returning_success_for_inactive_user_fails_closed()
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password, isActive: false);
        w.Authenticator.ForcedVerification = () => new CredentialVerification.Success(user);

        var result = await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct);

        Assert.IsType<WebLoginResult.AccountDisabled>(result);
        Assert.Empty(w.Store.Sessions);
    }

    [Fact]
    public async Task Previous_valid_session_is_revoked_as_superseded_only_on_success()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);
        var first = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct));

        // Failed attempts (wrong password, unknown user) with the old cookie leave it untouched.
        await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", "wrong", first.SessionId), AuthWorld.Ct);
        await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("nobody", Password, first.SessionId), AuthWorld.Ct);
        Assert.False(w.Store.IsRevoked(first.SessionId));

        // A disabled account failing does not revoke either.
        w.AddUser("off.user", Password, isActive: false);
        await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("off.user", Password, first.SessionId), AuthWorld.Ct);
        Assert.False(w.Store.IsRevoked(first.SessionId));

        w.Time.Advance(TimeSpan.FromMinutes(5));
        var second = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password, first.SessionId), AuthWorld.Ct));

        Assert.NotEqual(first.SessionId, second.SessionId);
        var old = w.Store.Sessions[first.SessionId];
        Assert.Equal(SessionRevocationReason.Superseded, old.RevokedReason);
        Assert.Equal(w.Now, old.RevokedAt);
        Assert.False(w.Store.IsRevoked(second.SessionId));
        var revokedEvent = Assert.Single(w.Events.Of(SecurityEventType.SessionRevoked));
        Assert.Equal(first.SessionId, revokedEvent.SessionId);
        Assert.Equal(SessionRevocationReason.Superseded, revokedEvent.RevocationReason);
    }

    [Fact]
    public async Task Previous_session_that_is_expired_revoked_or_unknown_is_not_touched_and_login_still_succeeds()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);
        var expired = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct));
        var revoked = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct));
        await w.Store.RevokeSessionAsync(revoked.SessionId, SessionRevocationReason.Logout, null, w.Now, AuthWorld.Ct);
        w.Time.Advance(TimeSpan.FromHours(9)); // idle expiry of the first sessions is 8 h

        foreach (var previous in new[] { expired.SessionId, revoked.SessionId, Guid.NewGuid() })
        {
            var result = await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password, previous), AuthWorld.Ct);
            Assert.IsType<WebLoginResult.Succeeded>(result);
        }

        Assert.Null(w.Store.Sessions[expired.SessionId].RevokedReason);
        Assert.Equal(SessionRevocationReason.Logout, w.Store.Sessions[revoked.SessionId].RevokedReason);
        Assert.Empty(w.Events.Of(SecurityEventType.SessionRevoked));
    }

    [Fact]
    public async Task Previous_session_of_another_user_is_superseded_too()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);
        w.AddUser("can.demir", Password);
        var ayse = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct));

        var can = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("can.demir", Password, ayse.SessionId), AuthWorld.Ct));

        Assert.Equal(SessionRevocationReason.Superseded, w.Store.Sessions[ayse.SessionId].RevokedReason);
        Assert.Equal("can.demir", can.User.UserName);
    }

    [Fact]
    public async Task Each_login_creates_a_new_session_id()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);

        var a = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct));
        var b = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct));

        Assert.NotEqual(a.SessionId, b.SessionId);
    }

    [Fact]
    public async Task Overlong_client_ip_is_truncated_to_the_column_size()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);

        await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password, null, new string('1', 80)), AuthWorld.Ct);

        Assert.Equal(45, Assert.Single(w.Store.Sessions.Values).CreatedIp!.Length);
    }

    [Fact]
    public async Task Empty_user_name_or_password_is_a_programming_error()
    {
        var w = new AuthWorld();
        await Assert.ThrowsAsync<ArgumentException>(() => w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("", Password), AuthWorld.Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", ""), AuthWorld.Ct));
        Assert.Empty(w.Authenticator.ReceivedUserNames);
    }
}
