using System.Reflection;
using System.Text.Json;
using YapiMarket.Application.Auth;

namespace YapiMarket.UnitTests.Auth;

// Unit-level hygiene checks on what the Application hands to the security event log. They do not prove what the real logger
// writes (Infrastructure/Api) nor that no other code path logs secrets; that needs the captured-log integration test (T13).
public class SecurityEventHygieneTests
{
    private const string Password = "Sup3r-Secret-Passw0rd!";

    [Fact]
    public async Task No_event_of_a_full_scenario_contains_a_password_token_or_user_name()
    {
        var w = new AuthWorld();
        w.AddUser("ayse.kaya", Password);
        var secrets = new List<string> { Password, "ayse.kaya", "wrong-Passw0rd-sentinel", "unknown.person" };

        // Web: failure, success, supersede, logout.
        await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", "wrong-Passw0rd-sentinel", null, "198.51.100.2"), AuthWorld.Ct);
        await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("unknown.person", Password, null, "198.51.100.2"), AuthWorld.Ct);
        var web1 = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password, null, "198.51.100.2"), AuthWorld.Ct));
        var web2 = Assert.IsType<WebLoginResult.Succeeded>(await w.LoginWithCookie.ExecuteAsync(new WebLoginCommand("ayse.kaya", Password, web1.SessionId, "198.51.100.2"), AuthWorld.Ct));
        await w.Logout.ExecuteAsync(web2.SessionId, web2.User.UserId, "198.51.100.2", AuthWorld.Ct);

        // Mobile: issue, refresh, reuse, revoke.
        var issued = Assert.IsType<IssueTokensResult.Succeeded>(await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password, "phone", "198.51.100.3"), AuthWorld.Ct)).Tokens;
        var refreshed = Assert.IsType<RefreshTokensResult.Succeeded>(await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(issued.RefreshToken, "198.51.100.3"), AuthWorld.Ct)).Tokens;
        await w.RefreshTokens.ExecuteAsync(new RefreshTokensCommand(issued.RefreshToken, "198.51.100.3"), AuthWorld.Ct); // reuse
        await w.RevokeToken.ExecuteAsync(refreshed.RefreshToken, "198.51.100.3", AuthWorld.Ct);
        var again = Assert.IsType<IssueTokensResult.Succeeded>(await w.IssueTokens.ExecuteAsync(new IssueTokensCommand("ayse.kaya", Password), AuthWorld.Ct)).Tokens;
        await w.RevokeToken.ExecuteAsync(again.RefreshToken, null, AuthWorld.Ct);

        secrets.AddRange([issued.RefreshToken, issued.AccessToken, refreshed.RefreshToken, refreshed.AccessToken, again.RefreshToken, again.AccessToken]);

        Assert.NotEmpty(w.Events.Events);
        foreach (var ev in w.Events.Events)
        {
            var texts = new[] { ev.ToString(), JsonSerializer.Serialize(ev) };
            foreach (var secret in secrets)
            {
                Assert.All(texts, text => Assert.DoesNotContain(secret, text, StringComparison.OrdinalIgnoreCase));
            }
        }
    }

    [Fact]
    public void Security_event_has_no_member_that_could_carry_free_text_other_than_the_client_ip()
    {
        var allowed = new HashSet<Type>
        {
            typeof(SecurityEventType), typeof(DateTimeOffset), typeof(Guid?), typeof(AuthChannel?), typeof(SessionRevocationReason?), typeof(SecurityOperation?),
        };

        var properties = typeof(SecurityEvent).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.Name != "EqualityContract");

        foreach (var p in properties)
        {
            if (p.Name == nameof(SecurityEvent.ClientIp))
            {
                Assert.Equal(typeof(string), p.PropertyType);
                continue;
            }

            Assert.Contains(p.PropertyType, allowed);
        }
    }

    [Fact]
    public void Secret_carrying_values_redact_their_string_form()
    {
        var command1 = new WebLoginCommand("ayse.kaya", Password, null, "198.51.100.2");
        var command2 = new IssueTokensCommand("ayse.kaya", Password, "phone");
        var command3 = new RefreshTokensCommand("REFRESH-SECRET-VALUE");
        var request = new RotateRefreshTokenRequest("REFRESH-SECRET-VALUE", DateTimeOffset.UnixEpoch, TimeSpan.FromDays(7));
        var refresh = new IssuedRefreshToken("REFRESH-SECRET-VALUE", DateTimeOffset.UnixEpoch);
        var access = new IssuedAccessToken("ACCESS-SECRET-VALUE", DateTimeOffset.UnixEpoch);
        var issue = new TokenIssue(Guid.NewGuid(), "ACCESS-SECRET-VALUE", DateTimeOffset.UnixEpoch, "REFRESH-SECRET-VALUE", DateTimeOffset.UnixEpoch,
            new CurrentUser(Guid.NewGuid(), "u", "U", [], []));
        object[] values =
        [
            command1, command2, command3, request, refresh, access, issue,
            new IssueTokensResult.Succeeded(issue), new RefreshTokensResult.Succeeded(issue),
            new RefreshRotationResult.Rotated(Guid.NewGuid(), Guid.NewGuid(), refresh),
        ];

        foreach (var value in values)
        {
            var text = value.ToString()!;
            Assert.DoesNotContain("SECRET", text);
            Assert.DoesNotContain(Password, text);
            Assert.DoesNotContain("ayse.kaya", text);
        }
    }
}
