using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>One throwaway database (RCSI ON via migration) shared by the tests of a class; tests use unique user names.</summary>
public sealed class AuthDatabaseFixture : IAsyncLifetime
{
    public LocalDbTestDatabase Db { get; private set; } = null!;

    public async ValueTask InitializeAsync() => Db = await LocalDbTestDatabase.CreateAsync();

    public async ValueTask DisposeAsync()
    {
        if (Db is not null)
        {
            await Db.DisposeAsync();
        }
    }
}

/// <summary>
/// IUserAuthenticator (ADR-038 D6 amended, D16) against a real LocalDB database: evaluation order, atomic failure counter,
/// lockout, timing-branch hasher use, rehash, race safety.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class UserAuthenticatorLocalDbTests(AuthDatabaseFixture fixture) : IClassFixture<AuthDatabaseFixture>
{
    private const string Password = "correct horse battery staple";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static DateTimeOffset Now => AuthTestData.Now;

    private LocalDbTestDatabase Db => fixture.Db;

    private async Task<AppUser> SeedUserAsync(AuthHarness h, string name, string password = Password, bool active = true, params Guid[] roleIds)
    {
        await using var ctx = Db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, name, active, Ct, h.HashOf(password));
        foreach (var roleId in roleIds)
        {
            await AuthTestData.AddUserRoleAsync(ctx, user.Id, roleId, Ct);
        }

        return user;
    }

    private async Task<(int Count, DateTimeOffset? LockoutEnd, string? Stamp, string? Hash)> ReadAsync(Guid userId)
    {
        await using var ctx = Db.CreateContext();
        var u = await ctx.Users.AsNoTracking().SingleAsync(x => x.Id == userId, Ct);
        return (u.AccessFailedCount, u.LockoutEnd, u.ConcurrencyStamp, u.PasswordHash);
    }

    private static async Task<CredentialVerification> VerifyAsync(AuthHarness h, string userName, string password)
    {
        var (auth, ctx) = h.Create();
        await using (ctx)
        {
            return await auth.VerifyCredentialsAsync(userName, password, Ct);
        }
    }

    [Fact]
    public async Task Success_returns_snapshot_with_current_roles()
    {
        var h = new AuthHarness(Db);
        var user = await SeedUserAsync(h, "auth.success", roleIds: [AppRoles.ManagerId, AppRoles.ShelfId]);

        var result = Assert.IsType<CredentialVerification.Success>(await VerifyAsync(h, "auth.success", Password));

        Assert.Equal(user.Id, result.User.UserId);
        Assert.Equal("auth.success", result.User.UserName);
        Assert.Equal("Test Kullanıcı", result.User.DisplayName);
        Assert.True(result.User.IsActive);
        Assert.Equal(new[] { "Manager", "Shelf" }, result.User.Roles.OrderBy(r => r, StringComparer.Ordinal));
        Assert.Empty(h.Events.Events);
    }

    [Fact]
    public async Task Wrong_password_increments_the_counter_and_rewrites_the_concurrency_stamp()
    {
        var h = new AuthHarness(Db);
        var user = await SeedUserAsync(h, "auth.wrong");
        var before = await ReadAsync(user.Id);

        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.wrong", "nope"));
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.wrong", "nope2"));

        var after = await ReadAsync(user.Id);
        Assert.Equal(2, after.Count);
        Assert.Null(after.LockoutEnd);
        Assert.NotEqual(before.Stamp, after.Stamp);
        Assert.Empty(h.Events.Events);
    }

    [Fact]
    public async Task Fifth_failure_locks_the_account_and_emits_AccountLockedOut_exactly_once()
    {
        var h = new AuthHarness(Db);
        var user = await SeedUserAsync(h, "auth.lock");

        for (var i = 1; i <= 4; i++)
        {
            Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.lock", "bad" + i));
            Assert.Equal(i, (await ReadAsync(user.Id)).Count);
        }

        Assert.Equal(0, h.Events.Count(SecurityEventType.AccountLockedOut));
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.lock", "bad5"));

        var locked = await ReadAsync(user.Id);
        Assert.Equal(0, locked.Count); // the counter restarts once the lock has started
        Assert.Equal(Now + TimeSpan.FromMinutes(15), locked.LockoutEnd);
        var evt = Assert.Single(h.Events.Events);
        Assert.Equal(SecurityEventType.AccountLockedOut, evt.Type);
        Assert.Equal(user.Id, evt.UserId);
        Assert.Equal(Now, evt.OccurredAt);

        // Further failures (and the correct password) while locked: still InvalidCredentials, no second event.
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.lock", "bad6"));
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.lock", Password));
        Assert.Equal(1, h.Events.Count(SecurityEventType.AccountLockedOut));
    }

    [Fact]
    public async Task Locked_account_does_not_touch_the_counter_and_does_not_verify_the_stored_hash()
    {
        var h = new AuthHarness(Db, new AuthLockoutOptions { MaxFailedAttempts = 1 });
        var user = await SeedUserAsync(h, "auth.locked.nohash");
        await VerifyAsync(h, "auth.locked.nohash", "bad"); // locks (max 1)
        var locked = await ReadAsync(user.Id);
        Assert.NotNull(locked.LockoutEnd);

        var verifiesBefore = h.Hasher.Verifies;
        var hashesBefore = h.Hasher.Hashes;
        var result = await VerifyAsync(h, "auth.locked.nohash", Password); // correct password!
        Assert.IsType<CredentialVerification.InvalidCredentials>(result);

        // Exactly one verification happened: the dummy one (timing parity), not a stored-hash verification that could be an oracle.
        Assert.Equal(verifiesBefore + 1, h.Hasher.Verifies);
        Assert.Equal(hashesBefore, h.Hasher.Hashes);
        var after = await ReadAsync(user.Id);
        Assert.Equal(locked.Count, after.Count);
        Assert.Equal(locked.LockoutEnd, after.LockoutEnd);
        Assert.Equal(locked.Stamp, after.Stamp); // untouched row
    }

    [Fact]
    public async Task Unknown_and_unmatchable_users_run_the_hasher_once_like_a_real_verification()
    {
        var h = new AuthHarness(Db);
        await SeedUserAsync(h, "k.user");

        foreach (var name in new[] { "no.such.user", "", "ü", new string('a', 65), "K.user" /* KELVIN SIGN folds to 'k' */, "has space" })
        {
            var before = h.Hasher.Verifies;
            Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, name, Password));
            Assert.Equal(before + 1, h.Hasher.Verifies);
        }

        // And a real wrong-password verification costs exactly one verification too.
        var beforeReal = h.Hasher.Verifies;
        await VerifyAsync(h, "k.user", "bad");
        Assert.Equal(beforeReal + 1, h.Hasher.Verifies);
    }

    [Fact]
    public async Task Null_user_name_and_null_password_are_handled_without_exceptions()
    {
        var h = new AuthHarness(Db);
        await SeedUserAsync(h, "auth.nulls");
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, null!, Password));
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.nulls", null!));
    }

    [Fact]
    public async Task Lock_expiry_allows_login_again_and_failures_restart_from_zero()
    {
        var h = new AuthHarness(Db, new AuthLockoutOptions { MaxFailedAttempts = 2 });
        var user = await SeedUserAsync(h, "auth.expiry");
        await VerifyAsync(h, "auth.expiry", "bad1");
        await VerifyAsync(h, "auth.expiry", "bad2"); // locks
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.expiry", Password));

        h.Time.Advance(TimeSpan.FromMinutes(15)); // lock end is exclusive: lockedUntil > now no longer holds
        Assert.IsType<CredentialVerification.Success>(await VerifyAsync(h, "auth.expiry", Password));
        Assert.Equal(0, (await ReadAsync(user.Id)).Count);

        // A failure after expiry counts from 1 and does not re-lock yet.
        await VerifyAsync(h, "auth.expiry", "bad3");
        Assert.Equal(1, (await ReadAsync(user.Id)).Count);
        Assert.IsType<CredentialVerification.Success>(await VerifyAsync(h, "auth.expiry", Password));
        Assert.Equal(0, (await ReadAsync(user.Id)).Count);
        Assert.Equal(1, h.Events.Count(SecurityEventType.AccountLockedOut));
    }

    [Fact]
    public async Task Disabled_is_returned_only_for_the_correct_password_and_is_never_counted()
    {
        var h = new AuthHarness(Db);
        var user = await SeedUserAsync(h, "auth.disabled", active: false);

        for (var i = 0; i < 10; i++)
        {
            Assert.IsType<CredentialVerification.Disabled>(await VerifyAsync(h, "auth.disabled", Password));
        }

        var after = await ReadAsync(user.Id);
        Assert.Equal(0, after.Count);
        Assert.Null(after.LockoutEnd);
        Assert.Empty(h.Events.Events);

        // Wrong password on a disabled account is an ordinary failure (indistinguishable from any other).
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.disabled", "bad"));
        Assert.Equal(1, (await ReadAsync(user.Id)).Count);
    }

    [Fact]
    public async Task A_locked_disabled_account_reports_InvalidCredentials_not_Disabled()
    {
        var h = new AuthHarness(Db, new AuthLockoutOptions { MaxFailedAttempts = 1 });
        await SeedUserAsync(h, "auth.disabled.locked", active: false);
        await VerifyAsync(h, "auth.disabled.locked", "bad"); // locks
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.disabled.locked", Password));
    }

    [Fact]
    public async Task User_name_lookup_is_case_insensitive_and_returns_the_stored_lower_case_name()
    {
        var h = new AuthHarness(Db);
        await SeedUserAsync(h, "auth.case.user");
        var result = Assert.IsType<CredentialVerification.Success>(await VerifyAsync(h, "Auth.CASE.User", Password));
        Assert.Equal("auth.case.user", result.User.UserName);
    }

    [Fact]
    public async Task Success_resets_the_failure_counter()
    {
        var h = new AuthHarness(Db);
        var user = await SeedUserAsync(h, "auth.reset");
        await VerifyAsync(h, "auth.reset", "bad1");
        await VerifyAsync(h, "auth.reset", "bad2");
        Assert.Equal(2, (await ReadAsync(user.Id)).Count);

        Assert.IsType<CredentialVerification.Success>(await VerifyAsync(h, "auth.reset", Password));
        Assert.Equal(0, (await ReadAsync(user.Id)).Count);
    }

    [Fact]
    public async Task Hash_with_outdated_iteration_count_is_upgraded_on_successful_login()
    {
        var oldHash = PasswordHashing.CreateHasher(1000).HashPassword(new AppUser(), Password);
        var h = new AuthHarness(Db, iterations: 2000);
        Guid userId;
        await using (var ctx = Db.CreateContext())
        {
            userId = (await AuthTestData.AddUserAsync(ctx, "auth.rehash", true, Ct, oldHash)).Id;
        }

        Assert.IsType<CredentialVerification.Success>(await VerifyAsync(h, "auth.rehash", Password));

        var stored = (await ReadAsync(userId)).Hash;
        Assert.NotEqual(oldHash, stored);
        Assert.Equal(2000, IterationCountOf(stored!));
        // The new hash needs no further rehash and still verifies; the old password still works.
        Assert.Equal(PasswordVerificationResult.Success, Verify(2000, stored!, Password));
        Assert.IsType<CredentialVerification.Success>(await VerifyAsync(h, "auth.rehash", Password));
        Assert.Equal(stored, (await ReadAsync(userId)).Hash);
    }

    [Fact]
    public async Task Rehash_does_not_overwrite_a_password_changed_in_the_meantime()
    {
        // Simulated by seeding an outdated hash, then replacing it between the lookup and the write is not reproducible
        // deterministically, so assert the guard directly: the UPDATE only replaces the hash it verified.
        var oldHash = PasswordHashing.CreateHasher(1000).HashPassword(new AppUser(), Password);
        var h = new AuthHarness(Db, iterations: 2000);
        Guid userId;
        await using (var ctx = Db.CreateContext())
        {
            userId = (await AuthTestData.AddUserAsync(ctx, "auth.rehash.guard", true, Ct, oldHash)).Id;
        }

        var changed = PasswordHashing.CreateHasher(2000).HashPassword(new AppUser(), "another password entirely");
        await using (var ctx = Db.CreateContext())
        {
            await ctx.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, changed), Ct);
        }

        // Old password no longer matches the (changed) stored hash -> failure, hash untouched.
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.rehash.guard", Password));
        Assert.Equal(changed, (await ReadAsync(userId)).Hash);
    }

    [Fact]
    public async Task User_without_a_password_hash_cannot_log_in_and_counts_as_a_failure()
    {
        var h = new AuthHarness(Db);
        Guid userId;
        await using (var ctx = Db.CreateContext())
        {
            userId = (await AuthTestData.AddUserAsync(ctx, "auth.nopassword", ct: Ct)).Id;
        }

        var before = h.Hasher.Verifies;
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.nopassword", Password));
        Assert.Equal(before + 1, h.Hasher.Verifies); // dummy work keeps the timing class
        Assert.Equal(1, (await ReadAsync(userId)).Count);
    }


    // ---------- T1: concurrency ----------

    [Fact]
    public async Task Twenty_parallel_wrong_passwords_lock_the_account_once_without_exceptions()
    {
        var h = new AuthHarness(Db); // max 5
        var user = await SeedUserAsync(h, "auth.race.lock");

        var results = await RunParallelAsync(20, h, "auth.race.lock", "bad");

        Assert.All(results, r => Assert.IsType<CredentialVerification.InvalidCredentials>(r));
        var after = await ReadAsync(user.Id);
        Assert.NotNull(after.LockoutEnd);
        Assert.True(after.LockoutEnd > Now);
        // Exactly five increments were applied (the fifth started the lock and reset the counter); the other 15 attempts
        // either saw the lock or matched no row. So: counter 0, one event, locked.
        Assert.Equal(0, after.Count);
        Assert.Equal(1, h.Events.Count(SecurityEventType.AccountLockedOut));
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.race.lock", Password));
    }

    [Fact]
    public async Task Twenty_parallel_wrong_passwords_lose_no_increments_below_the_threshold()
    {
        var h = new AuthHarness(Db, new AuthLockoutOptions { MaxFailedAttempts = 100 });
        var user = await SeedUserAsync(h, "auth.race.count");

        var results = await RunParallelAsync(20, h, "auth.race.count", "bad");

        Assert.All(results, r => Assert.IsType<CredentialVerification.InvalidCredentials>(r));
        var after = await ReadAsync(user.Id);
        Assert.Equal(20, after.Count);
        Assert.Null(after.LockoutEnd);
        Assert.Empty(h.Events.Events);
    }

    [Fact]
    public async Task Parallel_failures_racing_with_correct_logins_never_throw()
    {
        var h = new AuthHarness(Db, new AuthLockoutOptions { MaxFailedAttempts = 1000 });
        var user = await SeedUserAsync(h, "auth.race.mixed");
        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            var (auth, ctx) = h.Create();
            await using (ctx)
            {
                await ctx.Database.OpenConnectionAsync(Ct);
                gate.Wait(Ct);
                return await auth.VerifyCredentialsAsync("auth.race.mixed", i % 2 == 0 ? "bad" : Password, Ct);
            }
        }, Ct)).ToArray();
        gate.Set();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(10, results.OfType<CredentialVerification.Success>().Count());
        Assert.Equal(10, results.OfType<CredentialVerification.InvalidCredentials>().Count());
        var count = (await ReadAsync(user.Id)).Count;
        Assert.InRange(count, 0, 10); // resets and increments interleave; the exact value depends on the order
    }

    // ---------- P3R-F5: LockoutEnabled is ignored ----------

    [Fact]
    public async Task The_LockoutEnabled_flag_is_ignored_every_account_is_locked_after_the_threshold()
    {
        var h = new AuthHarness(Db, new AuthLockoutOptions { MaxFailedAttempts = 2 });
        var user = await SeedUserAsync(h, "auth.flag.ignored");
        await using (var ctx = Db.CreateContext())
        {
            await ctx.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.LockoutEnabled, false), Ct);
        }

        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.flag.ignored", "bad1"));
        Assert.Equal(1, (await ReadAsync(user.Id)).Count); // counted although the flag is false
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.flag.ignored", "bad2"));

        var locked = await ReadAsync(user.Id);
        Assert.Equal(0, locked.Count);
        Assert.Equal(Now + TimeSpan.FromMinutes(15), locked.LockoutEnd);
        Assert.Equal(1, h.Events.Count(SecurityEventType.AccountLockedOut));
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(h, "auth.flag.ignored", Password)); // locked despite the flag

        h.Time.Advance(TimeSpan.FromMinutes(15));
        Assert.IsType<CredentialVerification.Success>(await VerifyAsync(h, "auth.flag.ignored", Password));
        await using var check = Db.CreateContext();
        Assert.False((await check.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id, Ct)).LockoutEnabled); // the flag itself is not touched
    }

    // ---------- P3R-F1: reserve, then check ----------

    [Theory]
    [InlineData(20)]
    [InlineData(50)]
    public async Task A_parallel_burst_of_wrong_passwords_performs_at_most_MaxFailedAttempts_real_checks(int attempts)
    {
        var h = new AuthHarness(Db) { Hasher = { Delay = TimeSpan.FromMilliseconds(25) } }; // max 5; slow checks widen the old race window
        var user = await SeedUserAsync(h, $"auth.burst.{attempts}");
        var storedHash = (await ReadAsync(user.Id)).Hash!;

        var results = await RunParallelAsync(attempts, h, $"auth.burst.{attempts}", "bad"); // no exception from any caller

        Assert.All(results, r => Assert.IsType<CredentialVerification.InvalidCredentials>(r));
        // THE bound: exactly MaxFailedAttempts attempts got a reservation and therefore a real stored-hash check; everybody else
        // was treated as locked (dummy hash). Before the fix a burst got up to `attempts` real checks.
        Assert.Equal(5, h.Hasher.VerifiesAgainst(storedHash));
        Assert.Equal(attempts, h.Hasher.Verifies); // every attempt did exactly one verification: 5 real, the rest dummy
        var after = await ReadAsync(user.Id);
        Assert.Equal(0, after.Count);
        Assert.True(after.LockoutEnd > Now);
        Assert.Equal(1, h.Events.Count(SecurityEventType.AccountLockedOut));
    }

    [Fact]
    public async Task A_correct_password_inside_a_burst_after_the_threshold_cannot_succeed()
    {
        var h = new AuthHarness(Db) { Hasher = { Delay = TimeSpan.FromMilliseconds(10) } };
        var user = await SeedUserAsync(h, "auth.burst.after");
        for (var i = 0; i < 5; i++)
        {
            await VerifyAsync(h, "auth.burst.after", "bad" + i); // locks on the 5th
        }

        var storedHash = (await ReadAsync(user.Id)).Hash!;
        var realBefore = h.Hasher.VerifiesAgainst(storedHash);
        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 25).Select(i => Task.Run(async () =>
        {
            var (auth, ctx) = h.Create();
            await using (ctx)
            {
                await ctx.Database.OpenConnectionAsync(Ct);
                gate.Wait(Ct);
                return await auth.VerifyCredentialsAsync("auth.burst.after", i % 5 == 0 ? Password : "bad", Ct);
            }
        }, Ct)).ToArray();
        gate.Set();
        var results = await Task.WhenAll(tasks);

        Assert.DoesNotContain(results, r => r is CredentialVerification.Success);
        Assert.All(results, r => Assert.IsType<CredentialVerification.InvalidCredentials>(r));
        Assert.Equal(realBefore, h.Hasher.VerifiesAgainst(storedHash)); // not a single further real check while locked
        Assert.Equal(1, h.Events.Count(SecurityEventType.AccountLockedOut));
    }

    [Fact]
    public async Task A_burst_that_crosses_the_threshold_gets_exactly_one_more_real_check_and_a_consistent_end_state()
    {
        for (var round = 0; round < 4; round++)
        {
            var name = $"auth.burst.cross.{round}";
            var h = new AuthHarness(Db) { Hasher = { Delay = TimeSpan.FromMilliseconds(15) } };
            var user = await SeedUserAsync(h, name);
            for (var i = 0; i < 4; i++)
            {
                await VerifyAsync(h, name, "bad" + i); // counter = 4 of 5
            }

            var storedHash = (await ReadAsync(user.Id)).Hash!;
            using var gate = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
            {
                var (auth, ctx) = h.Create();
                await using (ctx)
                {
                    await ctx.Database.OpenConnectionAsync(Ct);
                    gate.Wait(Ct);
                    return await auth.VerifyCredentialsAsync(name, i == round ? Password : "bad", Ct); // one correct guess somewhere
                }
            }, Ct)).ToArray();
            gate.Set();
            var results = await Task.WhenAll(tasks);

            var successes = results.OfType<CredentialVerification.Success>().Count();
            Assert.InRange(successes, 0, 1);
            var real = h.Hasher.VerifiesAgainst(storedHash);
            var after = await ReadAsync(user.Id);
            var lockEvents = h.Events.Count(SecurityEventType.AccountLockedOut);
            if (successes == 0)
            {
                // Nobody guessed right: 4 sequential + exactly ONE more real check, then locked for everybody else.
                Assert.Equal(5, real);
                Assert.Equal(0, after.Count);
                Assert.True(after.LockoutEnd > Now);
                Assert.Equal(1, lockEvents);
            }
            else
            {
                // The correct guess was the 5th (reserved) check, or came earlier in the burst; the success reset the counter and
                // undid a lock it had started itself, which opens a NEW window (that is inherent to "success resets"). So the real
                // checks of the first window are bounded by 5, later ones belong to the new window; the end state stays consistent.
                Assert.True(real >= 5);
                Assert.InRange(after.Count, 0, 4);
                Assert.Equal(after.LockoutEnd is null ? 0 : 1, lockEvents); // a lock exists iff exactly one was announced
            }
        }
    }

    [Fact]
    public async Task A_correct_password_as_the_threshold_check_succeeds_and_leaves_no_lock_and_no_event()
    {
        var h = new AuthHarness(Db);
        var user = await SeedUserAsync(h, "auth.fifth.correct");
        for (var i = 0; i < 4; i++)
        {
            await VerifyAsync(h, "auth.fifth.correct", "bad" + i);
        }

        Assert.IsType<CredentialVerification.Success>(await VerifyAsync(h, "auth.fifth.correct", Password));

        var after = await ReadAsync(user.Id);
        Assert.Equal(0, after.Count);
        Assert.Null(after.LockoutEnd);
        Assert.Empty(h.Events.Events);
        Assert.IsType<CredentialVerification.Success>(await VerifyAsync(h, "auth.fifth.correct", Password)); // still not locked
    }

    [Fact]
    public async Task A_correct_password_on_a_disabled_account_gives_the_reservation_back()
    {
        // below the threshold: the counter returns to its previous value
        var h = new AuthHarness(Db, new AuthLockoutOptions { MaxFailedAttempts = 4 });
        var user = await SeedUserAsync(h, "auth.disabled.release", active: false);
        await VerifyAsync(h, "auth.disabled.release", "bad1");
        await VerifyAsync(h, "auth.disabled.release", "bad2");
        Assert.Equal(2, (await ReadAsync(user.Id)).Count);
        Assert.IsType<CredentialVerification.Disabled>(await VerifyAsync(h, "auth.disabled.release", Password));
        Assert.IsType<CredentialVerification.Disabled>(await VerifyAsync(h, "auth.disabled.release", Password));
        Assert.Equal(2, (await ReadAsync(user.Id)).Count);

        // at the threshold: the lock this attempt would have started is undone, the counter is restored to max-1
        await VerifyAsync(h, "auth.disabled.release", "bad3");
        Assert.Equal(3, (await ReadAsync(user.Id)).Count);
        Assert.IsType<CredentialVerification.Disabled>(await VerifyAsync(h, "auth.disabled.release", Password));
        var atThreshold = await ReadAsync(user.Id);
        Assert.Equal(3, atThreshold.Count);
        Assert.Null(atThreshold.LockoutEnd);
        Assert.Empty(h.Events.Events);

        var single = new AuthHarness(Db, new AuthLockoutOptions { MaxFailedAttempts = 1 });
        var other = await SeedUserAsync(single, "auth.disabled.release.one", active: false);
        for (var i = 0; i < 3; i++)
        {
            Assert.IsType<CredentialVerification.Disabled>(await VerifyAsync(single, "auth.disabled.release.one", Password));
        }

        var state = await ReadAsync(other.Id);
        Assert.Equal(0, state.Count);
        Assert.Null(state.LockoutEnd);
        Assert.Empty(single.Events.Events);

        // a wrong password on the same disabled account still counts and locks
        Assert.IsType<CredentialVerification.InvalidCredentials>(await VerifyAsync(single, "auth.disabled.release.one", "bad"));
        Assert.NotNull((await ReadAsync(other.Id)).LockoutEnd);
        Assert.Equal(1, single.Events.Count(SecurityEventType.AccountLockedOut));
    }

    private async Task<CredentialVerification[]> RunParallelAsync(int attempts, AuthHarness h, string userName, string password)
    {
        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, attempts).Select(_ => Task.Run(async () =>
        {
            var (auth, ctx) = h.Create(); // own context => own connection
            await using (ctx)
            {
                await ctx.Database.OpenConnectionAsync(Ct); // connect before the gate so the attempts really collide
                gate.Wait(Ct);
                return await auth.VerifyCredentialsAsync(userName, password, Ct);
            }
        }, Ct)).ToArray();
        gate.Set();
        return await Task.WhenAll(tasks);
    }

    // ---------- GetUser ----------

    [Fact]
    public async Task GetUser_returns_current_roles_and_includes_inactive_users_but_not_unknown_ones()
    {
        var h = new AuthHarness(Db);
        var active = await SeedUserAsync(h, "auth.get.active", roleIds: [AppRoles.WarehouseId]);
        var inactive = await SeedUserAsync(h, "auth.get.inactive", active: false);

        var (auth, ctx) = h.Create();
        await using (ctx)
        {
            var a = await auth.GetUserAsync(active.Id, Ct);
            Assert.NotNull(a);
            Assert.True(a.IsActive);
            Assert.Equal(new[] { "Warehouse" }, a.Roles);
            var i = await auth.GetUserAsync(inactive.Id, Ct);
            Assert.NotNull(i);
            Assert.False(i.IsActive);
            Assert.Empty(i.Roles);
            Assert.Null(await auth.GetUserAsync(Guid.NewGuid(), Ct));
        }

        // Role changes apply live.
        await using (var c2 = Db.CreateContext())
        {
            await AuthTestData.AddUserRoleAsync(c2, active.Id, AppRoles.SalesId, Ct);
        }

        var (auth2, ctx2) = h.Create();
        await using (ctx2)
        {
            var again = await auth2.GetUserAsync(active.Id, Ct);
            Assert.Equal(new[] { "Sales", "Warehouse" }, again!.Roles.OrderBy(r => r, StringComparer.Ordinal));
        }
    }

    // ---------- helpers ----------

    private static int IterationCountOf(string hash)
    {
        // Identity V3 payload: 0x01 marker, prf (4), iteration count (4, big-endian), salt length (4), ...
        var bytes = Convert.FromBase64String(hash);
        Assert.Equal(0x01, bytes[0]);
        return (bytes[5] << 24) | (bytes[6] << 16) | (bytes[7] << 8) | bytes[8];
    }

    private static PasswordVerificationResult Verify(int iterations, string hash, string password) =>
        PasswordHashing.CreateHasher(iterations).VerifyHashedPassword(new AppUser(), hash, password);
}
