using YapiMarket.Application.Auth;

namespace YapiMarket.UnitTests.Auth;

public class GetCurrentUserTests
{
    [Fact]
    public void From_validated_session_maps_user_roles_and_permissions()
    {
        var user = new AuthUserSnapshot(Guid.NewGuid(), "ayse.kaya", "Ayşe Kaya", true, ["Sales", "Shelf"]);
        var now = DateTimeOffset.UnixEpoch;
        var session = new ValidatedSession(Guid.NewGuid(), AuthChannel.Web, now, now.AddHours(8), now.AddHours(12), user);

        var me = GetCurrentUser.From(session);

        Assert.Equal(user.UserId, me.UserId);
        Assert.Equal("ayse.kaya", me.UserName);
        Assert.Equal("Ayşe Kaya", me.DisplayName);
        Assert.Equal(new[] { "Shelf", "Sales" }, me.Roles);
        Assert.Equal(new[] { "Catalog.Read", "Replenishment.Edit", "Replenishment.Receive", "Sales.Create", "Stock.Count.Shelf", "Stock.Read", "Support.Submit" }, me.Permissions);
    }

    [Fact]
    public async Task Execute_returns_null_for_an_invalid_session()
    {
        var w = new AuthWorld();

        Assert.Null(await w.GetCurrentUser.ExecuteAsync(Guid.NewGuid(), AuthWorld.Ct));
    }

    [Fact]
    public async Task Execute_returns_the_user_for_a_valid_mobile_session()
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", "correct horse battery staple", true, AuthRoles.Purchasing);
        var tokens = Assert.IsType<IssueTokensResult.Succeeded>(
            await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", "correct horse battery staple"), AuthWorld.Ct)).Tokens;

        var me = await w.GetCurrentUser.ExecuteAsync(tokens.SessionId, AuthWorld.Ct);

        Assert.Equal(user.UserId, me!.UserId);
        Assert.Equal(new[] { "Purchasing" }, me.Roles);
    }
}
