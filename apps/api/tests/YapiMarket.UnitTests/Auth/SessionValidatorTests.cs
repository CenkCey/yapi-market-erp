using YapiMarket.Application.Auth;

namespace YapiMarket.UnitTests.Auth;

public class SessionValidatorTests
{
    private const string Password = "correct horse battery staple";

    private static async Task<(AuthWorld World, Guid SessionId, AuthUserSnapshot User)> WebSessionAsync()
    {
        var w = new AuthWorld();
        var user = w.AddUser("ayse.kaya", Password, true, AuthRoles.Warehouse);
        var login = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password), AuthWorld.Ct));
        return (w, login.SessionId, user);
    }

    [Fact]
    public async Task Valid_session_returns_user_and_roles()
    {
        var (w, sid, user) = await WebSessionAsync();

        var session = await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct);

        Assert.NotNull(session);
        Assert.Equal(sid, session.SessionId);
        Assert.Equal(user.UserId, session.User.UserId);
        Assert.Equal(new[] { "Warehouse" }, session.User.Roles);
    }

    [Fact]
    public async Task Unknown_revoked_idle_expired_absolute_expired_and_inactive_user_are_all_rejected()
    {
        var (w, sid, user) = await WebSessionAsync();
        Assert.Null(await w.SessionValidator.ValidateAsync(Guid.NewGuid(), AuthWorld.Ct));

        w.Directory.Update(user.UserId, isActive: false);
        Assert.Null(await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct));
        w.Directory.Update(user.UserId, isActive: true);
        Assert.NotNull(await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct));

        w.Time.Advance(TimeSpan.FromHours(8).Add(TimeSpan.FromSeconds(1)));
        Assert.Null(await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct)); // idle expired

        await w.Store.RevokeSessionAsync(sid, SessionRevocationReason.AdminRevoked, null, w.Now, AuthWorld.Ct);
        Assert.Null(await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct));
    }

    [Fact]
    public async Task Web_session_stops_at_the_absolute_cap_even_if_active_every_few_minutes()
    {
        var (w, sid, _) = await WebSessionAsync();
        var start = w.Now;

        // Activity at hour 7 would slide the idle window to hour 15, but it never goes beyond the cap at hour 12.
        w.Time.Advance(TimeSpan.FromHours(7));
        Assert.NotNull(await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct));

        Assert.Equal(start.AddHours(12), w.Store.Sessions[sid].IdleExpiresAt); // 7 h + 8 h = 15 h, capped to 12 h
        w.Time.Advance(TimeSpan.FromHours(5));
        Assert.Null(await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct));
    }

    [Fact]
    public async Task Faulty_store_that_returns_an_expired_or_mismatched_or_inactive_session_is_not_trusted()
    {
        var (w, sid, user) = await WebSessionAsync();
        var good = (await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct))!;

        foreach (var bad in new[]
        {
            good with { IdleExpiresAt = w.Now },
            good with { AbsoluteExpiresAt = w.Now },
            good with { SessionId = Guid.NewGuid() },
            good with { User = user with { IsActive = false } },
        })
        {
            w.Store.ValidateOverride = _ => bad;
            Assert.Null(await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct));
        }
    }

    [Fact]
    public async Task Touch_is_throttled_to_one_write_per_interval()
    {
        var (w, sid, _) = await WebSessionAsync();

        w.Time.Advance(TimeSpan.FromSeconds(30));
        await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct);
        Assert.Empty(w.Store.Touches);

        w.Time.Advance(TimeSpan.FromSeconds(30)); // exactly the interval since login
        await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct);
        Assert.Single(w.Store.Touches);

        w.Time.Advance(TimeSpan.FromSeconds(59));
        await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct);
        Assert.Single(w.Store.Touches);

        w.Time.Advance(TimeSpan.FromSeconds(1));
        await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct);
        Assert.Equal(2, w.Store.Touches.Count);
    }

    [Fact]
    public async Task Web_touch_slides_the_idle_expiry_by_the_idle_lifetime()
    {
        var (w, sid, _) = await WebSessionAsync();
        w.Time.Advance(TimeSpan.FromHours(2));

        await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct);

        var touch = Assert.Single(w.Store.Touches);
        Assert.Equal(w.Now.AddHours(8), touch.NewIdle);
        Assert.Equal(w.Now, w.Store.Sessions[sid].LastSeenAt);
    }

    [Fact]
    public async Task Web_touch_near_the_cap_slides_only_up_to_the_cap()
    {
        var (w, sid, _) = await WebSessionAsync();
        var cap = w.Now.AddHours(12);
        w.Time.Advance(TimeSpan.FromHours(7));
        await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct); // idle -> min(15h, 12h) = 12h
        w.Time.Advance(TimeSpan.FromHours(4));

        await w.SessionValidator.ValidateAsync(sid, AuthWorld.Ct);

        // Already at the cap: no later idle expiry exists, so only LastSeenAt is written.
        Assert.Equal(cap, w.Store.Touches[0].NewIdle);
        Assert.Null(w.Store.Touches[1].NewIdle);
    }

    [Fact]
    public async Task Mobile_touch_updates_last_seen_only_and_never_slides_the_idle_expiry()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);
        var tokens = Assert.IsType<IssueTokensResult.Succeeded>(await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password), AuthWorld.Ct)).Tokens;
        var idleBefore = w.Store.Sessions[tokens.SessionId].IdleExpiresAt;
        w.Time.Advance(TimeSpan.FromMinutes(10));

        Assert.NotNull(await w.SessionValidator.ValidateAsync(tokens.SessionId, AuthWorld.Ct));

        var touch = Assert.Single(w.Store.Touches);
        Assert.Null(touch.NewIdle);
        Assert.Equal(idleBefore, w.Store.Sessions[tokens.SessionId].IdleExpiresAt);
        Assert.Equal(w.Now, w.Store.Sessions[tokens.SessionId].LastSeenAt);
    }

    [Fact]
    public async Task Role_change_and_deactivation_take_effect_on_the_next_validation()
    {
        var (w, sid, user) = await WebSessionAsync();

        w.Directory.Update(user.UserId, roles: [AuthRoles.Sales, AuthRoles.Manager]);
        var me = await w.GetCurrentUser.ExecuteAsync(sid, AuthWorld.Ct);
        Assert.Equal(new[] { "Manager", "Sales" }, me!.Roles);

        w.Directory.Update(user.UserId, roles: []);
        me = await w.GetCurrentUser.ExecuteAsync(sid, AuthWorld.Ct);
        Assert.Empty(me!.Roles);
        Assert.Empty(me.Permissions);

        w.Directory.Update(user.UserId, isActive: false);
        Assert.Null(await w.GetCurrentUser.ExecuteAsync(sid, AuthWorld.Ct));
    }
}

public class SessionStampTests
{
    private static ValidatedSession Session(string sessionStamp, string userStamp) => new(
        Guid.NewGuid(), AuthChannel.Web, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), DateTimeOffset.UtcNow.AddHours(2),
        new AuthUserSnapshot(Guid.NewGuid(), "u", "U", true, [], false, userStamp), sessionStamp);

    [Fact]
    public async Task A_session_is_valid_only_while_its_stored_stamp_equals_the_users_current_stamp()
    {
        var w = new AuthWorld();
        ValidatedSession? returned = null;
        w.Store.ValidateOverride = id => returned is null ? null : returned with { SessionId = id };

        returned = Session("stamp-1", "stamp-1");
        Assert.NotNull(await w.SessionValidator.ValidateAsync(Guid.NewGuid(), AuthWorld.Ct));

        returned = Session("stamp-1", "stamp-2"); // rotated by a password reset or deactivation (ADR-038 F11)
        Assert.Null(await w.SessionValidator.ValidateAsync(Guid.NewGuid(), AuthWorld.Ct));

        returned = Session("", "stamp-2"); // a session without a stamp is never valid for a user that has one
        Assert.Null(await w.SessionValidator.ValidateAsync(Guid.NewGuid(), AuthWorld.Ct));
    }

    [Fact]
    public void Snapshots_sessions_and_new_sessions_never_print_the_stamp_or_the_password_bodies_their_values()
    {
        var snapshot = new AuthUserSnapshot(Guid.NewGuid(), "u", "U", true, [], true, "secret-stamp-value");
        Assert.DoesNotContain("secret-stamp-value", snapshot.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-stamp-value", Session("secret-stamp-value", "secret-stamp-value").ToString(), StringComparison.Ordinal);
        var created = new NewAuthSession(Guid.NewGuid(), AuthChannel.Web, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "secret-stamp-value");
        Assert.DoesNotContain("secret-stamp-value", created.ToString(), StringComparison.Ordinal);
        Assert.True(CurrentUser.From(snapshot).MustChangePassword);
    }

    [Theory]
    [InlineData("Ayşe Kaya", true)]
    [InlineData("A", true)]
    [InlineData("", false)]
    [InlineData("bad‮name", false)] // right-to-left override (format character)
    [InlineData("tab\there", false)]
    public void Display_name_rules(string name, bool valid) => Assert.Equal(valid, UserInputRules.IsValidDisplayName(name));

    [Fact]
    public void Display_name_is_limited_to_100_characters()
    {
        Assert.True(UserInputRules.IsValidDisplayName(new string('x', 100)));
        Assert.False(UserInputRules.IsValidDisplayName(new string('x', 101)));
        Assert.False(UserInputRules.IsValidDisplayName("lone \uD800 surrogate"));
    }
}
