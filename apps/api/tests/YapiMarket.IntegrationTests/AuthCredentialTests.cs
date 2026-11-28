using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.IntegrationTests.Support;

namespace YapiMarket.IntegrationTests;

// Credential handling over HTTP: lockout, anti-enumeration, timing (hasher spy), password length (T1, T2, T17, N1).
[Collection(ApiCollection.Name)]
[Trait("Category", "LocalDb")]
public class AuthCredentialTests(ApiFixture fx)
{
    private static (ApiFactory Factory, SpyPasswordHasher Spy) SpyFactory(ApiFixture fx)
    {
        var spy = new SpyPasswordHasher(PasswordHashing.CreateHasher(ApiFixture.TestIterationCount));
        var factory = new ApiFactory(fx, "Production") { ExtraServices = s => s.AddSingleton<IPasswordHasher<AppUser>>(spy) };
        return (factory, spy);
    }

    private static Task<HttpResponseMessage> TokenAsync(ApiFactory factory, string userName, string password) =>
        ApiFixture.NewClient(factory).PostJsonAsync(AuthHttp.Tokens, new { userName, password });

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_and_the_correct_password_is_then_not_accepted_T1()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        for (var i = 0; i < 5; i++)
        {
            await ProblemAssert.ProblemAsync(await TokenAsync(fx.Factory, user.UserName, "wrong-" + i), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        }

        var locked = await TokenAsync(fx.Factory, user.UserName, user.Password);
        await ProblemAssert.ProblemAsync(locked, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS"); // NOT ACCOUNT_LOCKED
        Assert.Empty(await AuthHttp.SessionsOfAsync(fx, user.Id));

        // The web login behaves the same way.
        var client = ApiFixture.NewClient(fx.Factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(client);
        await ProblemAssert.ProblemAsync(
            await client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = user.Password }, xsrf), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
    }

    [Fact]
    public async Task Locked_account_with_the_correct_password_gives_the_same_body_as_a_wrong_password_and_as_an_unknown_user_T2()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        for (var i = 0; i < 5; i++) await TokenAsync(fx.Factory, user.UserName, "wrong-" + i);

        var lockedCorrect = await TokenAsync(fx.Factory, user.UserName, user.Password);
        var lockedWrong = await TokenAsync(fx.Factory, user.UserName, "not-the-password");
        var unknown = await TokenAsync(fx.Factory, "nobody." + Guid.NewGuid().ToString("N")[..8], user.Password);

        var bodies = new List<string>();
        foreach (var r in new[] { lockedCorrect, lockedWrong, unknown })
        {
            await ProblemAssert.ProblemAsync(r, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
            Assert.Equal("Bearer", r.Headers.WwwAuthenticate.ToString());
            bodies.Add((await AuthHttp.StableProblemAsync(r)));
        }

        Assert.Single(bodies.Distinct());
        // A healthy wrong-password answer (not locked) is identical too.
        var healthy = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var healthyWrong = await TokenAsync(fx.Factory, healthy.UserName, "wrong");
        Assert.Equal(bodies[0], await AuthHttp.StableProblemAsync(healthyWrong));
    }

    [Fact]
    public async Task Hasher_runs_in_every_failure_branch_and_never_verifies_the_stored_hash_while_locked_N1()
    {
        var (factory, spy) = SpyFactory(fx);
        await using var _ = factory;
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        string storedHash;
        await using (var db = fx.Db.CreateContext())
        {
            storedHash = (await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)).PasswordHash!;
        }

        // Warm up (DummyPasswordHash hashes once on first resolution), then observe each branch.
        await TokenAsync(factory, user.UserName, "warm-up");
        spy.Reset();

        // wrong password: exactly one verification against the STORED hash
        await TokenAsync(factory, user.UserName, "wrong-password");
        Assert.Equal([storedHash], spy.VerifiedHashes);
        spy.Reset();

        // unknown user: one verification, against a hash that is not any user's stored hash
        await TokenAsync(factory, "nobody." + Guid.NewGuid().ToString("N")[..8], "whatever");
        var unknownHash = Assert.Single(spy.VerifiedHashes);
        Assert.NotEqual(storedHash, unknownHash);
        spy.Reset();

        // lock the account (3 more wrong attempts: 5 in total counting the two above... use a fresh loop to be exact)
        for (var i = 0; i < 5; i++) await TokenAsync(factory, user.UserName, "wrong-" + i);
        spy.Reset();

        // locked: the hasher IS invoked (comparable timing) but with the dummy hash, never the stored one, even for the correct password
        var locked = await TokenAsync(factory, user.UserName, user.Password);
        await ProblemAssert.ProblemAsync(locked, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        var lockedHash = Assert.Single(spy.VerifiedHashes);
        Assert.NotEqual(storedHash, lockedHash);
        Assert.Equal(unknownHash, lockedHash); // same dummy hash as the unknown-user branch
    }

    [Fact]
    public async Task Twenty_parallel_wrong_passwords_never_500_and_end_with_a_locked_account_T1()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => TokenAsync(fx.Factory, user.UserName, "wrong-" + i)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode));
        await ProblemAssert.ProblemAsync(await TokenAsync(fx.Factory, user.UserName, user.Password), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        await using var db = fx.Db.CreateContext();
        var stored = await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id);
        Assert.True(stored.LockoutEnd > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Overlong_password_is_rejected_with_400_before_any_hashing_T17()
    {
        var (factory, spy) = SpyFactory(fx);
        await using var _ = factory;
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        await TokenAsync(factory, user.UserName, "warm-up");
        spy.Reset();

        var emoji129 = string.Concat(Enumerable.Repeat("\U0001F600", 129)); // 129 code points (258 UTF-16 units)
        foreach (var password in new[] { new string('x', 129), emoji129, new string('z', 200) })
        {
            var response = await TokenAsync(factory, user.UserName, password);
            await ProblemAssert.ValidationAsync(response, "password");
        }

        var client = ApiFixture.NewClient(factory);
        var xsrf = await ApiFixture.FetchXsrfAsync(client);
        await ProblemAssert.ValidationAsync(
            await client.PostJsonAsync(AuthHttp.Login, new { userName = user.UserName, password = new string('y', 129) }, xsrf), "password");

        Assert.Empty(spy.VerifiedHashes);
        Assert.Equal(0, spy.HashCalls);

        // 128 code points (emoji) is accepted by validation and simply fails authentication (hashing happens).
        var accepted = await TokenAsync(factory, user.UserName, string.Concat(Enumerable.Repeat("\U0001F600", 128)));
        await ProblemAssert.ProblemAsync(accepted, HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
        Assert.Single(spy.VerifiedHashes);
    }

    [Fact]
    public async Task Password_is_not_trimmed_and_a_user_can_log_in_with_leading_and_trailing_spaces()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf], password: "  spaced password  ");

        Assert.Equal(HttpStatusCode.OK, (await TokenAsync(fx.Factory, user.UserName, "  spaced password  ")).StatusCode);
        await ProblemAssert.ProblemAsync(await TokenAsync(fx.Factory, user.UserName, "spaced password"), HttpStatusCode.Unauthorized, "INVALID_CREDENTIALS");
    }

    [Fact]
    public async Task Successful_login_resets_the_failure_counter()
    {
        var user = await fx.CreateUserAsync([AuthRoles.Shelf]);
        for (var i = 0; i < 4; i++) await TokenAsync(fx.Factory, user.UserName, "wrong-" + i);
        Assert.Equal(HttpStatusCode.OK, (await TokenAsync(fx.Factory, user.UserName, user.Password)).StatusCode);
        for (var i = 0; i < 4; i++) await TokenAsync(fx.Factory, user.UserName, "wrong-" + i);

        Assert.Equal(HttpStatusCode.OK, (await TokenAsync(fx.Factory, user.UserName, user.Password)).StatusCode); // 4 + 4 failures never reached 5 in a row
    }

    [Fact]
    public async Task Self_registration_does_not_exist_T16()
    {
        foreach (var path in new[] { "/api/v1/auth/register", "/api/v1/register", "/api/v1/users", "/register", "/Identity/Account/Register", "/api/v1/auth/forgot-password" })
        {
            var anonymous = await fx.Anonymous().PostAsync(path, null);
            Assert.True(anonymous.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound, $"{path}: {anonymous.StatusCode}");
        }

        var authed = fx.ClientWithBearer(AuthRoles.Manager);
        foreach (var path in new[] { "/api/v1/auth/register", "/api/v1/register" })
        {
            await ProblemAssert.ProblemAsync(await authed.PostAsync(path, null), HttpStatusCode.NotFound, "NOT_FOUND");
        }

        // POST /api/v1/users exists since 0.5.21 (createUser, Manager only, a Manager-chosen password): anonymous callers still get 401 above and a
        // non-Manager is refused; nobody can register themselves.
        var warehouse = fx.ClientWithBearer(AuthRoles.Warehouse);
        await ProblemAssert.ProblemAsync(await warehouse.PostAsync("/api/v1/users", null), HttpStatusCode.Forbidden, "FORBIDDEN");
    }
}
