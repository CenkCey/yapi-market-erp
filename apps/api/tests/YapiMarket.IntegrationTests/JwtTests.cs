using System.Net;
using Microsoft.IdentityModel.Tokens;
using YapiMarket.Api.Auth;
using YapiMarket.Application.Auth;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

// JWT validation (T11, T12): every negative case is 401 UNAUTHENTICATED with `Bearer error="invalid_token"`; real sessions behind the tokens.
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class JwtTests(ApiFixture fx)
{
    private const string Url = "/api/v1/units";

    private async Task AssertRejectedAsync(string token, bool invalidTokenChallenge = true)
    {
        var response = await AuthHttp.BearerClient(fx.Factory, token).GetAsync(Url);
        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Equal(invalidTokenChallenge ? "Bearer error=\"invalid_token\"" : "Bearer", response.Headers.WwwAuthenticate.ToString());
    }

    private async Task<(Guid UserId, Guid SessionId)> LiveSessionAsync()
    {
        var s = await fx.SharedMobileAsync(AuthRoles.Shelf);
        return (s.User.Id, s.SessionId);
    }

    [Fact]
    public async Task A_forged_token_with_the_standard_shape_is_accepted_sanity_for_the_negative_cases()
    {
        var (user, sid) = await LiveSessionAsync();
        var response = await AuthHttp.BearerClient(fx.Factory, fx.ForgedToken(user, sid)).GetAsync(Url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Wrong_issuer_audience_and_typ_are_rejected()
    {
        var (u, s) = await LiveSessionAsync();
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.Issuer = "someone-else"));
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.Audience = "other-api"));
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.TokenType = "JWT"));
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.TokenType = null));
    }

    [Fact]
    public async Task Missing_or_malformed_sid_sub_jti_and_exp_are_rejected()
    {
        var (u, s) = await LiveSessionAsync();
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.Claims.Remove("sid")));
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.Claims.Remove("jti")));
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.Claims.Remove("sub")));
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.Claims["sid"] = "not-a-guid"));
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.Claims["sub"] = "not-a-guid"));
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.Claims["jti"] = ""));
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => d.Expires = null));
    }

    [Fact]
    public async Task Unknown_missing_and_retired_key_ids_and_wrong_key_material_are_rejected()
    {
        var (u, s) = await LiveSessionAsync();
        await AssertRejectedAsync(fx.ForgedToken(u, s, kid: "k-unknown"));                          // kid not listed
        await AssertRejectedAsync(fx.ForgedToken(u, s, kid: null));                                 // no kid: nothing is guessed
        await AssertRejectedAsync(fx.ForgedToken(u, s, key: fx.RetiredKey, kid: "k-retired"));      // retired key dropped from the ring
        await AssertRejectedAsync(fx.ForgedToken(u, s, key: fx.RetiredKey, kid: ApiFixture.ActiveKid)); // right kid, wrong key
        await AssertRejectedAsync(fx.ForgedToken(u, s, key: fx.OldKey, kid: ApiFixture.ActiveKid));     // kid selects the key; no "try all"
    }

    [Fact]
    public async Task Key_rotation_old_listed_key_still_validates_and_newly_issued_tokens_use_the_active_key()
    {
        var (u, s) = await LiveSessionAsync();
        // A token minted under the previous key (still listed, not active) keeps working during the rotation window.
        var response = await AuthHttp.BearerClient(fx.Factory, fx.ForgedToken(u, s, key: fx.OldKey, kid: ApiFixture.OldKid)).GetAsync(Url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var fresh = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler().ReadJsonWebToken((await fx.SharedMobileAsync(AuthRoles.Shelf)).AccessToken);
        Assert.Equal(ApiFixture.ActiveKid, fresh.Kid);
    }

    [Fact]
    public async Task Tokens_signed_with_other_algorithms_or_unsigned_are_rejected()
    {
        var (u, s) = await LiveSessionAsync();
        await AssertRejectedAsync(ApiFixture.UnsignedToken(u, s));
        foreach (var alg in new[] { SecurityAlgorithms.HmacSha384, SecurityAlgorithms.HmacSha512 })
        {
            await AssertRejectedAsync(fx.ForgedToken(u, s, d =>
                d.SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(System.Security.Cryptography.RandomNumberGenerator.GetBytes(64)) { KeyId = ApiFixture.ActiveKid }, alg)));
        }
    }

    [Fact]
    public async Task Expired_and_not_yet_valid_tokens_respect_the_30_second_skew()
    {
        var (u, s) = await LiveSessionAsync();
        var now = DateTime.UtcNow;
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => { d.NotBefore = now.AddMinutes(-10); d.IssuedAt = now.AddMinutes(-10); d.Expires = now.AddSeconds(-45); }));
        await AssertRejectedAsync(fx.ForgedToken(u, s, d => { d.NotBefore = now.AddSeconds(45); d.Expires = now.AddMinutes(15); }));

        foreach (var token in new[]
                 {
                     fx.ForgedToken(u, s, d => { d.NotBefore = now.AddMinutes(-10); d.IssuedAt = now.AddMinutes(-10); d.Expires = now.AddSeconds(-20); }),
                     fx.ForgedToken(u, s, d => { d.NotBefore = now.AddSeconds(20); d.Expires = now.AddMinutes(15); }),
                 })
        {
            Assert.Equal(HttpStatusCode.OK, (await AuthHttp.BearerClient(fx.Factory, token).GetAsync(Url)).StatusCode);
        }
    }

    [Fact]
    public async Task Sub_that_differs_from_the_session_user_is_rejected()
    {
        var mine = await fx.CreateUserAsync([AuthRoles.Manager]);
        var other = await fx.CreateUserAsync([AuthRoles.Manager]);
        var session = await fx.SignInMobileAsync(mine);

        // Valid signature and a valid sid, but the subject is someone else's id.
        await AssertRejectedAsync(fx.ForgedToken(other.Id, session.SessionId));
        // Unknown session id.
        await AssertRejectedAsync(fx.ForgedToken(mine.Id, Guid.NewGuid()));
        // The genuine token still works.
        Assert.Equal(HttpStatusCode.OK, (await AuthHttp.BearerClient(fx.Factory, session.AccessToken).GetAsync(Url)).StatusCode);
    }

    [Fact]
    public async Task Token_of_a_revoked_session_is_rejected_immediately()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var session = await fx.SignInMobileAsync(user);
        var client = AuthHttp.BearerClient(fx.Factory, session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Url)).StatusCode);

        Assert.Equal(1, await AuthHttp.RevokeAllAsync(fx.Factory, user.Id));

        await AssertRejectedAsync(session.AccessToken);
    }

    [Fact]
    public async Task Garbage_and_empty_bearer_values()
    {
        await AssertRejectedAsync("not.a.jwt");
        await AssertRejectedAsync("a.b.c");
        await AssertRejectedAsync(new string('x', 9000));

        foreach (var header in new[] { "", "Bearer", "Bearer " })
        {
            var client = fx.Anonymous();
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", header);
            var response = await client.GetAsync(Url);
            await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
            Assert.Equal("Bearer", response.Headers.WwwAuthenticate.ToString());
        }
    }

    [Fact]
    public async Task Access_token_expires_with_the_injected_clock_after_15_minutes()
    {
        var clock = new OffsetTimeProvider();
        await using var factory = new ApiFactory(fx, "Production") { Clock = clock };
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var session = await fx.SignInMobileAsync(user, factory);
        var client = AuthHttp.BearerClient(factory, session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Url)).StatusCode);

        clock.Offset = TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(31);
        var response = await client.GetAsync(Url);
        await ProblemAssert.ProblemAsync(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        Assert.Equal("Bearer error=\"invalid_token\"", response.Headers.WwwAuthenticate.ToString());
    }

    // ---------- key configuration validation (T12) ----------

    private static ApiFactory FactoryWith(ApiFixture fx, Dictionary<string, string?> settings, bool withAuth = true) =>
        new(fx, "Production", withAuth) { Settings = settings };

    private static string Describe(Exception ex) => ex.ToString();

    [Theory]
    [InlineData("short")]
    [InlineData("not base64 !!!")]
    [InlineData("")]
    public void Short_non_base64_or_missing_key_material_fails_startup_without_echoing_the_value(string key)
    {
        using var factory = FactoryWith(Fixture, new() { ["Auth:Jwt:Keys:0:Key"] = key });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("Auth:Jwt", Describe(ex));
        if (key.Length > 0) Assert.DoesNotContain(key, Describe(ex));
    }

    private ApiFixture Fixture => fx;

    [Fact]
    public void A_31_byte_key_fails_and_a_32_byte_key_is_accepted()
    {
        var short31 = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(31));
        using (var factory = FactoryWith(fx, new() { ["Auth:Jwt:Keys:0:Key"] = short31 }))
        {
            Assert.Contains("32 bytes", Describe(Assert.ThrowsAny<Exception>(() => factory.CreateClient())));
        }

        var ok32 = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        using var good = FactoryWith(fx, new() { ["Auth:Jwt:Keys:0:Key"] = ok32 });
        good.CreateClient().Dispose();
    }

    [Fact]
    public void Constant_byte_keys_are_rejected()
    {
        var weak = Convert.ToBase64String(new byte[48]);
        using var factory = FactoryWith(fx, new() { ["Auth:Jwt:Keys:0:Key"] = weak });
        Assert.Contains("not random", Describe(Assert.ThrowsAny<Exception>(() => factory.CreateClient())));
    }

    [Fact]
    public void Zero_or_two_active_keys_and_duplicate_or_missing_key_ids_fail_startup()
    {
        foreach (var settings in new[]
                 {
                     new Dictionary<string, string?> { ["Auth:Jwt:Keys:0:Active"] = "false" },                     // no active key
                     new Dictionary<string, string?> { ["Auth:Jwt:Keys:1:Active"] = "true" },                      // two active keys
                     new Dictionary<string, string?> { ["Auth:Jwt:Keys:1:Kid"] = ApiFixture.ActiveKid },           // duplicate kid
                     new Dictionary<string, string?> { ["Auth:Jwt:Keys:0:Kid"] = "" },                              // missing kid
                     new Dictionary<string, string?> { ["Auth:Jwt:Issuer"] = "" },                                  // missing issuer
                     new Dictionary<string, string?> { ["Auth:Jwt:Audience"] = "" },                                // missing audience
                 })
        {
            using var factory = FactoryWith(fx, settings);
            Assert.Contains("Auth:Jwt", Describe(Assert.ThrowsAny<Exception>(() => factory.CreateClient())));
        }
    }

    [Fact]
    public void Missing_key_list_fails_startup()
    {
        using var factory = FactoryWith(fx, [], withAuth: false);
        Assert.Contains("Auth:Jwt", Describe(Assert.ThrowsAny<Exception>(() => factory.CreateClient())));
    }

    [Fact]
    public void Key_settings_validation_unit_cases()
    {
        string K(int bytes) => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(bytes));
        JwtSettings S(params JwtKeySettings[] keys) => new() { Issuer = "i", Audience = "a", Keys = [.. keys] };

        Assert.Null(S(new JwtKeySettings { Kid = "a", Key = K(32), Active = true }).Validate());
        Assert.Null(S(new JwtKeySettings { Kid = "a", Key = K(48), Active = true }, new JwtKeySettings { Kid = "b", Key = K(32), Active = false }).Validate());
        Assert.NotNull(S().Validate());
        Assert.NotNull(S(new JwtKeySettings { Kid = "a", Key = K(32), Active = false }).Validate());
        Assert.NotNull(S(new JwtKeySettings { Kid = "a", Key = K(31), Active = true }).Validate());
        Assert.NotNull(S(new JwtKeySettings { Kid = "a", Key = "%%%", Active = true }).Validate());
        Assert.NotNull(S(new JwtKeySettings { Kid = "a", Key = null, Active = true }).Validate());
        Assert.NotNull(S(new JwtKeySettings { Kid = "a", Key = K(32), Active = true }, new JwtKeySettings { Kid = "a", Key = K(32), Active = false }).Validate());
        Assert.Equal(2, JwtKeyRing.Create(S(new JwtKeySettings { Kid = "a", Key = K(32), Active = true }, new JwtKeySettings { Kid = "b", Key = K(32) })).Keys.Count);
        Assert.Equal("a", JwtKeyRing.Create(S(new JwtKeySettings { Kid = "b", Key = K(32) }, new JwtKeySettings { Kid = "a", Key = K(32), Active = true })).Active.KeyId);
    }
}
