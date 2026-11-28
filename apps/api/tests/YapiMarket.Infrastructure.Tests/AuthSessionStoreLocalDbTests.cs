using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using YapiMarket.Application.Auth;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.TestSupport;
using App = YapiMarket.Application.Auth;
using Ent = YapiMarket.Infrastructure.Identity;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// IAuthSessionStore (ADR-038 D4/D5, threats T4/T5/T6) against a real LocalDB database with READ_COMMITTED_SNAPSHOT ON. One
/// shared throwaway database per class; every test uses its own users, sessions and tokens.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class AuthSessionStoreLocalDbTests(AuthDatabaseFixture fixture) : IClassFixture<AuthDatabaseFixture>
{
    private static readonly TimeSpan Idle = TimeSpan.FromDays(7);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static DateTimeOffset Now => AuthTestData.Now;

    private LocalDbTestDatabase Db => fixture.Db;

    private sealed record Started(Guid UserId, Guid SessionId, string Token);

    /// <summary>Creates a user, a mobile session and its first refresh token through the port itself.</summary>
    private async Task<Started> StartMobileAsync(string userName, DateTimeOffset? absolute = null, bool active = true, App.AuthChannel channel = App.AuthChannel.Mobile)
    {
        await using var ctx = Db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, userName, active, Ct);
        var store = new AuthSessionStore(ctx);
        var sid = await store.CreateSessionAsync(
            new NewAuthSession(user.Id, channel, "iPhone 15", "203.0.113.7", Now, Now + Idle, absolute ?? Now.AddDays(30), user.SecurityStamp!), Ct);
        var token = await store.IssueRefreshTokenAsync(sid, Now, Now + Idle, Ct);
        return new Started(user.Id, sid, token.Token);
    }

    private async Task<T> WithStoreAsync<T>(Func<AuthSessionStore, Task<T>> action)
    {
        await using var ctx = Db.CreateContext();
        return await action(new AuthSessionStore(ctx));
    }

    private Task<RefreshRotationResult> RotateAsync(string token, DateTimeOffset now) =>
        WithStoreAsync(s => s.RotateRefreshTokenAsync(new RotateRefreshTokenRequest(token, now, Idle), Ct));

    private async Task<Ent.AuthSession> SessionAsync(Guid sessionId)
    {
        await using var ctx = Db.CreateContext();
        return await ctx.AuthSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId, Ct);
    }

    private async Task<List<Ent.RefreshToken>> TokensAsync(Guid sessionId)
    {
        await using var ctx = Db.CreateContext();
        return await ctx.RefreshTokens.AsNoTracking().Where(t => t.SessionId == sessionId).OrderBy(t => t.Id).ToListAsync(Ct);
    }

    private async Task ExecAsync(Func<YapiMarketDbContext, Task> action)
    {
        await using var ctx = Db.CreateContext();
        await action(ctx);
    }

    // ---------- create / validate ----------

    [Fact]
    public async Task Create_inserts_an_active_session_with_LastSeenAt_equal_to_CreatedAt()
    {
        var s = await StartMobileAsync("store.create", channel: App.AuthChannel.Web);

        var row = await SessionAsync(s.SessionId);
        Assert.Equal(s.UserId, row.UserId);
        Assert.Equal(Ent.AuthChannel.Web, row.Channel);
        Assert.Equal("iPhone 15", row.DeviceLabel);
        Assert.Equal("203.0.113.7", row.CreatedIp);
        Assert.Equal(Now, row.CreatedAt);
        Assert.Equal(row.CreatedAt, row.LastSeenAt);
        Assert.Equal(Now + Idle, row.IdleExpiresAt);
        Assert.Equal(Now.AddDays(30), row.AbsoluteExpiresAt);
        Assert.Null(row.RevokedAt);
        Assert.Null(row.RevokedReason);
    }

    [Fact]
    public async Task Validate_returns_session_user_and_roles_with_exactly_one_command()
    {
        var s = await StartMobileAsync("store.validate");
        await ExecAsync(async c =>
        {
            await AuthTestData.AddUserRoleAsync(c, s.UserId, AppRoles.ManagerId, Ct);
            await AuthTestData.AddUserRoleAsync(c, s.UserId, AppRoles.ShelfId, Ct);
        });

        var counter = new CommandCounter();
        var options = new DbContextOptionsBuilder<YapiMarketDbContext>().UseSqlServer(Db.ConnectionString).AddInterceptors(counter).Options;
        await using var ctx = new YapiMarketDbContext(options);
        var store = new AuthSessionStore(ctx);

        var v = await store.ValidateSessionAsync(s.SessionId, Now.AddMinutes(5), Ct);

        Assert.Equal(1, counter.Count);
        Assert.NotNull(v);
        Assert.Equal(s.SessionId, v.SessionId);
        Assert.Equal(App.AuthChannel.Mobile, v.Channel);
        Assert.Equal(Now, v.LastSeenAt);
        Assert.Equal(Now + Idle, v.IdleExpiresAt);
        Assert.Equal(Now.AddDays(30), v.AbsoluteExpiresAt);
        Assert.Equal(s.UserId, v.User.UserId);
        Assert.Equal("store.validate", v.User.UserName);
        Assert.True(v.User.IsActive);
        Assert.Equal(new[] { "Manager", "Shelf" }, v.User.Roles.OrderBy(r => r, StringComparer.Ordinal));
        Assert.Empty(ctx.ChangeTracker.Entries()); // no tracking
    }

    [Fact]
    public async Task Validate_returns_null_for_revoked_expired_and_inactive_cases_and_unknown_ids()
    {
        var revoked = await StartMobileAsync("store.val.revoked");
        await WithStoreAsync(s => s.RevokeSessionAsync(revoked.SessionId, App.SessionRevocationReason.Logout, null, Now, Ct));
        Assert.Null(await WithStoreAsync(s => s.ValidateSessionAsync(revoked.SessionId, Now, Ct)));

        var live = await StartMobileAsync("store.val.edges");
        // idle expiry is exclusive: valid 1 tick before, invalid at the instant
        Assert.NotNull(await WithStoreAsync(s => s.ValidateSessionAsync(live.SessionId, Now + Idle - TimeSpan.FromTicks(1), Ct)));
        Assert.Null(await WithStoreAsync(s => s.ValidateSessionAsync(live.SessionId, Now + Idle, Ct)));

        // absolute cap earlier than idle: cap wins, also exclusive
        var capped = await StartMobileAsync("store.val.capped", absolute: Now.AddHours(2));
        Assert.NotNull(await WithStoreAsync(s => s.ValidateSessionAsync(capped.SessionId, Now.AddHours(2) - TimeSpan.FromTicks(1), Ct)));
        Assert.Null(await WithStoreAsync(s => s.ValidateSessionAsync(capped.SessionId, Now.AddHours(2), Ct)));

        // null absolute cap = no cap
        await ExecAsync(c => c.AuthSessions.Where(x => x.Id == live.SessionId).ExecuteUpdateAsync(u => u.SetProperty(x => x.AbsoluteExpiresAt, (DateTimeOffset?)null), Ct));
        Assert.NotNull(await WithStoreAsync(s => s.ValidateSessionAsync(live.SessionId, Now + Idle - TimeSpan.FromSeconds(1), Ct)));

        var inactive = await StartMobileAsync("store.val.inactive");
        await ExecAsync(c => c.Users.Where(u => u.Id == inactive.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false), Ct));
        Assert.Null(await WithStoreAsync(s => s.ValidateSessionAsync(inactive.SessionId, Now, Ct)));

        Assert.Null(await WithStoreAsync(s => s.ValidateSessionAsync(Guid.NewGuid(), Now, Ct)));
    }

    // ---------- touch ----------

    [Fact]
    public async Task Touch_updates_LastSeenAt_and_slides_idle_expiry_only_forward()
    {
        var s = await StartMobileAsync("store.touch");
        var t1 = Now.AddMinutes(10);

        await WithStoreAsync(async st => { await st.TouchSessionAsync(s.SessionId, t1, t1 + Idle, Ct); return 0; });
        var a = await SessionAsync(s.SessionId);
        Assert.Equal(t1, a.LastSeenAt);
        Assert.Equal(t1 + Idle, a.IdleExpiresAt);

        // An older touch (out-of-order) neither moves LastSeenAt nor the idle expiry backwards.
        await WithStoreAsync(async st => { await st.TouchSessionAsync(s.SessionId, Now.AddMinutes(1), Now.AddMinutes(1) + Idle, Ct); return 0; });
        var b = await SessionAsync(s.SessionId);
        Assert.Equal(t1, b.LastSeenAt);
        Assert.Equal(t1 + Idle, b.IdleExpiresAt);

        // Without a new idle expiry only LastSeenAt moves.
        var t2 = t1.AddMinutes(5);
        await WithStoreAsync(async st => { await st.TouchSessionAsync(s.SessionId, t2, null, Ct); return 0; });
        var c = await SessionAsync(s.SessionId);
        Assert.Equal(t2, c.LastSeenAt);
        Assert.Equal(t1 + Idle, c.IdleExpiresAt);
    }

    [Fact]
    public async Task Touch_never_modifies_a_revoked_session_and_ignores_unknown_ids()
    {
        var s = await StartMobileAsync("store.touch.revoked");
        await WithStoreAsync(st => st.RevokeSessionAsync(s.SessionId, App.SessionRevocationReason.Logout, null, Now.AddMinutes(1), Ct));
        var before = await SessionAsync(s.SessionId);

        await WithStoreAsync(async st => { await st.TouchSessionAsync(s.SessionId, Now.AddHours(1), Now.AddDays(20), Ct); return 0; });
        await WithStoreAsync(async st => { await st.TouchSessionAsync(Guid.NewGuid(), Now, Now.AddDays(1), Ct); return 0; });

        var after = await SessionAsync(s.SessionId);
        Assert.Equal(before.LastSeenAt, after.LastSeenAt);
        Assert.Equal(before.IdleExpiresAt, after.IdleExpiresAt);
        Assert.Equal(before.RevokedAt, after.RevokedAt);
        Assert.Equal(Ent.SessionRevocationReason.Logout, after.RevokedReason);
        Assert.Null(await WithStoreAsync(st => st.ValidateSessionAsync(s.SessionId, Now.AddHours(1), Ct)));
    }

    [Fact]
    public async Task Parallel_touches_never_throw_and_end_at_the_latest_instant()
    {
        var s = await StartMobileAsync("store.touch.race");
        using var gate = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(1, 20).Select(i => Task.Run(async () =>
        {
            await using var ctx = Db.CreateContext();
            await ctx.Database.OpenConnectionAsync(Ct);
            gate.Wait(Ct);
            var at = Now.AddMinutes(i);
            await new AuthSessionStore(ctx).TouchSessionAsync(s.SessionId, at, at + Idle, Ct);
        }, Ct)).ToArray();
        gate.Set();
        await Task.WhenAll(tasks);

        var row = await SessionAsync(s.SessionId);
        Assert.Equal(Now.AddMinutes(20), row.LastSeenAt);
        Assert.Equal(Now.AddMinutes(20) + Idle, row.IdleExpiresAt);
    }

    [Fact]
    public async Task Touch_racing_with_a_revoke_cannot_resurrect_the_session()
    {
        for (var round = 0; round < 5; round++)
        {
            var s = await StartMobileAsync($"store.touch.revoke.race.{round}");
            using var gate = new ManualResetEventSlim(false);
            var touch = Task.Run(async () =>
            {
                await using var ctx = Db.CreateContext();
                await ctx.Database.OpenConnectionAsync(Ct);
                gate.Wait(Ct);
                for (var i = 1; i <= 10; i++)
                {
                    await new AuthSessionStore(ctx).TouchSessionAsync(s.SessionId, Now.AddMinutes(i), Now.AddMinutes(i) + Idle, Ct);
                }
            }, Ct);
            var revoke = Task.Run(async () =>
            {
                await using var ctx = Db.CreateContext();
                await ctx.Database.OpenConnectionAsync(Ct);
                gate.Wait(Ct);
                return await new AuthSessionStore(ctx).RevokeSessionAsync(s.SessionId, App.SessionRevocationReason.AdminRevoked, null, Now.AddMinutes(30), Ct);
            }, Ct);
            gate.Set();
            await Task.WhenAll(touch, revoke);

            Assert.True(await revoke);
            var row = await SessionAsync(s.SessionId);
            Assert.NotNull(row.RevokedAt);
            Assert.Equal(Ent.SessionRevocationReason.AdminRevoked, row.RevokedReason);
            Assert.Null(await WithStoreAsync(st => st.ValidateSessionAsync(s.SessionId, Now.AddMinutes(31), Ct)));
        }
    }

    // ---------- issue ----------

    [Fact]
    public async Task Issue_stores_only_the_sha256_hash_never_the_plaintext()
    {
        var started = await StartMobileAsync("store.issue");
        var expiresAt = Now.AddDays(3);

        var issued = await WithStoreAsync(s => s.IssueRefreshTokenAsync(started.SessionId, Now.AddMinutes(1), expiresAt, Ct));

        Assert.Equal(43, issued.Token.Length);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", issued.Token);
        Assert.Equal(expiresAt, issued.ExpiresAt);
        var rows = await TokensAsync(started.SessionId);
        Assert.Equal(2, rows.Count); // the one from StartMobileAsync + this one
        var row = rows[1];
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(issued.Token)), row.TokenHash);
        Assert.Equal(Now.AddMinutes(1), row.IssuedAt);
        Assert.Equal(expiresAt, row.ExpiresAt);
        Assert.Null(row.ConsumedAt);
        Assert.Null(row.ReplacedById);
    }

    [Fact]
    public async Task Issued_tokens_are_unique_and_the_first_one_stays_valid_for_rotation()
    {
        var s = await StartMobileAsync("store.issue.unique");
        var second = await WithStoreAsync(st => st.IssueRefreshTokenAsync(s.SessionId, Now, Now + Idle, Ct));
        Assert.NotEqual(s.Token, second.Token);
        Assert.IsType<RefreshRotationResult.Rotated>(await RotateAsync(s.Token, Now.AddMinutes(1)));
    }

    // ---------- rotate ----------

    [Fact]
    public async Task Rotate_consumes_the_old_token_links_ReplacedById_slides_the_session_and_returns_a_working_replacement()
    {
        var s = await StartMobileAsync("store.rotate");
        var t = Now.AddDays(2);

        var rotated = Assert.IsType<RefreshRotationResult.Rotated>(await RotateAsync(s.Token, t));

        Assert.Equal(s.SessionId, rotated.SessionId);
        Assert.Equal(s.UserId, rotated.UserId);
        Assert.Equal(t + Idle, rotated.NewToken.ExpiresAt); // below the 30-day cap
        Assert.NotEqual(s.Token, rotated.NewToken.Token);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", rotated.NewToken.Token);

        var rows = await TokensAsync(s.SessionId);
        Assert.Equal(2, rows.Count);
        Assert.Equal(t, rows[0].ConsumedAt);
        Assert.Equal(rows[1].Id, rows[0].ReplacedById);
        Assert.Null(rows[1].ConsumedAt);
        Assert.Equal(t, rows[1].IssuedAt);
        Assert.Equal(t + Idle, rows[1].ExpiresAt);
        Assert.Equal(RefreshTokenHasher.Hash(rotated.NewToken.Token), rows[1].TokenHash);

        var session = await SessionAsync(s.SessionId);
        Assert.Equal(t, session.LastSeenAt);
        Assert.Equal(t + Idle, session.IdleExpiresAt);
        Assert.Null(session.RevokedAt);

        // the replacement can be rotated in turn (chain)
        var again = Assert.IsType<RefreshRotationResult.Rotated>(await RotateAsync(rotated.NewToken.Token, t.AddDays(1)));
        Assert.Equal(t.AddDays(1) + Idle, again.NewToken.ExpiresAt);
    }

    [Fact]
    public async Task Rotate_caps_the_new_expiry_at_the_sessions_absolute_expiry()
    {
        var cap = Now.AddDays(8);
        var s = await StartMobileAsync("store.rotate.cap", absolute: cap);

        var rotated = Assert.IsType<RefreshRotationResult.Rotated>(await RotateAsync(s.Token, Now.AddDays(5))); // now+7d = day 12 > cap
        var expected = SessionLifetimeRules.IdleExpiry(Now.AddDays(5), Idle, cap);
        Assert.Equal(cap, expected);
        Assert.Equal(cap, rotated.NewToken.ExpiresAt);
        Assert.Equal(cap, (await SessionAsync(s.SessionId)).IdleExpiresAt);
        Assert.Equal(cap, (await TokensAsync(s.SessionId))[1].ExpiresAt);

        // at the cap instant the session can no longer be refreshed (cap exclusive); token expiry == cap as well
        Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(rotated.NewToken.Token, cap));
    }

    [Fact]
    public async Task Rotate_returns_Invalid_for_unknown_expired_and_malformed_tokens_without_exceptions()
    {
        var s = await StartMobileAsync("store.rotate.invalid");

        Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(RefreshTokenHasher.NewToken(), Now.AddMinutes(1))); // unknown
        Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(s.Token, Now + Idle)); // expired (exclusive)
        foreach (var bad in new[] { "", " ", "\t\n", new string('x', 600), "not a token!", "\0", "ünïcödé-ṫøkën", null! })
        {
            Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(bad, Now.AddMinutes(1)));
        }

        // nothing changed
        var rows = await TokensAsync(s.SessionId);
        Assert.Single(rows);
        Assert.Null(rows[0].ConsumedAt);
        Assert.Null((await SessionAsync(s.SessionId)).RevokedAt);
    }

    [Fact]
    public async Task Reuse_of_a_consumed_token_revokes_the_session_with_TokenReuse_and_kills_the_replacement()
    {
        var s = await StartMobileAsync("store.reuse");
        var rotated = Assert.IsType<RefreshRotationResult.Rotated>(await RotateAsync(s.Token, Now.AddHours(1)));

        var reuse = Assert.IsType<RefreshRotationResult.Reused>(await RotateAsync(s.Token, Now.AddHours(2)));

        Assert.Equal(s.SessionId, reuse.SessionId);
        Assert.Equal(s.UserId, reuse.UserId);
        var session = await SessionAsync(s.SessionId);
        Assert.Equal(Now.AddHours(2), session.RevokedAt);
        Assert.Equal(Ent.SessionRevocationReason.TokenReuse, session.RevokedReason);
        Assert.All(await TokensAsync(s.SessionId), t => Assert.NotNull(t.ConsumedAt)); // family dead
        Assert.Null(await WithStoreAsync(st => st.ValidateSessionAsync(s.SessionId, Now.AddHours(3), Ct)));

        // afterwards both old and new tokens are simply Invalid (session already revoked: no second Reused / no changes)
        Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(s.Token, Now.AddHours(3)));
        Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(rotated.NewToken.Token, Now.AddHours(3)));
        Assert.Equal(Now.AddHours(2), (await SessionAsync(s.SessionId)).RevokedAt);
    }

    [Fact]
    public async Task A_consumed_token_of_an_already_revoked_session_is_Invalid_and_keeps_the_first_reason()
    {
        var s = await StartMobileAsync("store.reuse.revoked");
        Assert.IsType<RefreshRotationResult.Rotated>(await RotateAsync(s.Token, Now.AddHours(1)));
        await WithStoreAsync(st => st.RevokeSessionAsync(s.SessionId, App.SessionRevocationReason.Logout, null, Now.AddHours(2), Ct));

        Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(s.Token, Now.AddHours(3)));

        var session = await SessionAsync(s.SessionId);
        Assert.Equal(Ent.SessionRevocationReason.Logout, session.RevokedReason);
        Assert.Equal(Now.AddHours(2), session.RevokedAt);
    }

    [Fact]
    public async Task Replay_of_a_consumed_token_of_an_already_revoked_session_logs_one_structured_warning_without_secrets()
    {
        var s = await StartMobileAsync("store.replay.log");
        var rotated = Assert.IsType<RefreshRotationResult.Rotated>(await RotateAsync(s.Token, Now.AddHours(1)));
        await WithStoreAsync(st => st.RevokeSessionAsync(s.SessionId, App.SessionRevocationReason.Logout, null, Now.AddHours(2), Ct));

        var logs = new CapturingLogProvider();
        using var factory = LoggerFactory.Create(b => b
            .SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        RefreshRotationResult result;
        await using (var ctx = Db.CreateContext())
        {
            var store = new AuthSessionStore(ctx, factory.CreateLogger<AuthSessionStore>());
            result = await store.RotateRefreshTokenAsync(new RotateRefreshTokenRequest(s.Token, Now.AddHours(3), Idle), Ct);
        }

        Assert.IsType<RefreshRotationResult.Invalid>(result); // the client-visible outcome is unchanged
        var warning = Assert.Single(logs.Lines, l => l.Contains("event=4101", StringComparison.Ordinal) && l.Contains("|Warning|", StringComparison.Ordinal));
        var sessionRef = SessionIdLogHash.Short(s.SessionId);
        Assert.Matches("^[0-9a-f]{12}$", sessionRef);
        Assert.Contains(sessionRef, warning);

        var output = string.Join('\n', logs.Lines);
        Assert.DoesNotContain(s.SessionId.ToString("D"), output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(s.SessionId.ToString("N"), output, StringComparison.OrdinalIgnoreCase);
        foreach (var token in new[] { s.Token, rotated.NewToken.Token })
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            Assert.DoesNotContain(token, output, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(hash), output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Convert.ToBase64String(hash), output, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Reuse_of_a_consumed_token_of_an_active_session_and_unknown_tokens_do_not_write_the_replay_warning()
    {
        var s = await StartMobileAsync("store.replay.quiet");
        Assert.IsType<RefreshRotationResult.Rotated>(await RotateAsync(s.Token, Now.AddHours(1)));

        var logs = new CapturingLogProvider();
        using var factory = LoggerFactory.Create(b => b
            .SetMinimumLevel(LogLevel.Trace).AddProvider(logs));
        await using (var ctx = Db.CreateContext())
        {
            var store = new AuthSessionStore(ctx, factory.CreateLogger<AuthSessionStore>());
            Assert.IsType<RefreshRotationResult.Reused>(await store.RotateRefreshTokenAsync(new RotateRefreshTokenRequest(s.Token, Now.AddHours(2), Idle), Ct));
            Assert.IsType<RefreshRotationResult.Invalid>(await store.RotateRefreshTokenAsync(new RotateRefreshTokenRequest(RefreshTokenHasher.NewToken(), Now.AddHours(2), Idle), Ct));
        }

        Assert.DoesNotContain(logs.Lines, l => l.Contains("event=4101", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Post_consume_check_failure_keeps_the_token_consumed_stores_no_new_token_and_returns_Invalid()
    {
        // (a) session revoked behind the store's back (token still unconsumed)
        var revoked = await StartMobileAsync("store.post.revoked");
        await ExecAsync(c => c.AuthSessions.Where(x => x.Id == revoked.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.RevokedAt, Now).SetProperty(x => x.RevokedReason, Ent.SessionRevocationReason.AdminRevoked), Ct));
        Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(revoked.Token, Now.AddMinutes(1)));
        await AssertSpentWithoutReplacementAsync(revoked.SessionId, Now.AddMinutes(1));

        // (b) absolute cap reached while the token itself has not expired
        var capped = await StartMobileAsync("store.post.capped", absolute: Now.AddDays(1));
        Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(capped.Token, Now.AddDays(1)));
        await AssertSpentWithoutReplacementAsync(capped.SessionId, Now.AddDays(1));
        Assert.Null((await SessionAsync(capped.SessionId)).RevokedAt); // an absolute-cap miss does not revoke

        // (c) user deactivated
        var inactive = await StartMobileAsync("store.post.inactive");
        await ExecAsync(c => c.Users.Where(u => u.Id == inactive.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false), Ct));
        Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(inactive.Token, Now.AddMinutes(1)));
        await AssertSpentWithoutReplacementAsync(inactive.SessionId, Now.AddMinutes(1));
        Assert.Equal(Now, (await SessionAsync(inactive.SessionId)).LastSeenAt); // session not slid

        // the spent token stays dead: presenting it again is a reuse of a consumed token of a still-active session
        Assert.IsType<RefreshRotationResult.Reused>(await RotateAsync(inactive.Token, Now.AddMinutes(2)));
    }

    private async Task AssertSpentWithoutReplacementAsync(Guid sessionId, DateTimeOffset consumedAt)
    {
        var rows = await TokensAsync(sessionId);
        var only = Assert.Single(rows);
        Assert.Equal(consumedAt, only.ConsumedAt);
        Assert.Null(only.ReplacedById);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(10)]
    public async Task Parallel_rotation_of_one_token_has_exactly_one_winner_and_the_reuse_revokes_the_session(int parallelism)
    {
        for (var round = 0; round < 3; round++)
        {
            var s = await StartMobileAsync($"store.race.{parallelism}.{round}");
            using var gate = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, parallelism).Select(_ => Task.Run(async () =>
            {
                await using var ctx = Db.CreateContext();
                await ctx.Database.OpenConnectionAsync(Ct);
                gate.Wait(Ct);
                return await new AuthSessionStore(ctx).RotateRefreshTokenAsync(new RotateRefreshTokenRequest(s.Token, Now.AddMinutes(1), Idle), Ct);
            }, Ct)).ToArray();
            gate.Set();
            var results = await Task.WhenAll(tasks); // no exception from any caller (deadlock victims are retried inside)

            // What is guaranteed: exactly ONE caller consumes the token (Rotated). Every loser blocks on the winner's row lock and only
            // evaluates after the winner committed, so it finds a CONSUMED token of a still-active session: the first loser revokes it
            // with TokenReuse (Reused), all later losers see the revoked session (Invalid).
            Assert.Single(results.OfType<RefreshRotationResult.Rotated>());
            Assert.Single(results.OfType<RefreshRotationResult.Reused>());
            Assert.Equal(parallelism - 2, results.OfType<RefreshRotationResult.Invalid>().Count());

            var session = await SessionAsync(s.SessionId);
            Assert.NotNull(session.RevokedAt);
            Assert.Equal(Ent.SessionRevocationReason.TokenReuse, session.RevokedReason);
            var tokens = await TokensAsync(s.SessionId);
            Assert.Equal(2, tokens.Count); // original + exactly one replacement, never more
            Assert.All(tokens, t => Assert.NotNull(t.ConsumedAt)); // family dead, including the winner's replacement
            Assert.Equal(tokens[1].Id, tokens[0].ReplacedById);

            // The winner's replacement no longer works (T4/T5).
            var winner = results.OfType<RefreshRotationResult.Rotated>().Single();
            Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(winner.NewToken.Token, Now.AddMinutes(2)));
        }
    }

    [Fact]
    public async Task Rotation_racing_with_a_revoke_never_throws_and_leaves_no_usable_token()
    {
        for (var round = 0; round < 8; round++)
        {
            var s = await StartMobileAsync($"store.rotate.revoke.race.{round}");
            using var gate = new ManualResetEventSlim(false);
            var rotate = Task.Run(async () =>
            {
                await using var ctx = Db.CreateContext();
                await ctx.Database.OpenConnectionAsync(Ct);
                gate.Wait(Ct);
                return await new AuthSessionStore(ctx).RotateRefreshTokenAsync(new RotateRefreshTokenRequest(s.Token, Now.AddMinutes(1), Idle), Ct);
            }, Ct);
            var revoke = Task.Run(async () =>
            {
                await using var ctx = Db.CreateContext();
                await ctx.Database.OpenConnectionAsync(Ct);
                gate.Wait(Ct);
                return await new AuthSessionStore(ctx).RevokeSessionByRefreshTokenAsync(s.Token, App.SessionRevocationReason.Logout, Now.AddMinutes(1), Ct);
            }, Ct);
            gate.Set();
            var rotation = await rotate;
            await revoke;

            // Whichever won, the session ends revoked and every token of the family is dead.
            var session = await SessionAsync(s.SessionId);
            Assert.NotNull(session.RevokedAt);
            Assert.Equal(Ent.SessionRevocationReason.Logout, session.RevokedReason);
            Assert.All(await TokensAsync(s.SessionId), t => Assert.NotNull(t.ConsumedAt));
            if (rotation is RefreshRotationResult.Rotated rotated)
            {
                Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(rotated.NewToken.Token, Now.AddMinutes(2)));
            }
        }
    }

    // ---------- revoke ----------

    [Fact]
    public async Task Revoke_by_token_revokes_the_session_once_first_reason_wins()
    {
        var s = await StartMobileAsync("store.revoke.token");

        var info = await WithStoreAsync(st => st.RevokeSessionByRefreshTokenAsync(s.Token, App.SessionRevocationReason.Logout, Now.AddMinutes(5), Ct));
        Assert.Equal(new RevokedSessionInfo(s.SessionId, s.UserId), info);

        var session = await SessionAsync(s.SessionId);
        Assert.Equal(Now.AddMinutes(5), session.RevokedAt);
        Assert.Equal(Ent.SessionRevocationReason.Logout, session.RevokedReason);
        Assert.Null(session.RevokedByUserId);
        Assert.All(await TokensAsync(s.SessionId), t => Assert.NotNull(t.ConsumedAt));

        // second call: nothing changed -> null; reason unchanged
        Assert.Null(await WithStoreAsync(st => st.RevokeSessionByRefreshTokenAsync(s.Token, App.SessionRevocationReason.AdminRevoked, Now.AddMinutes(9), Ct)));
        var after = await SessionAsync(s.SessionId);
        Assert.Equal(Ent.SessionRevocationReason.Logout, after.RevokedReason);
        Assert.Equal(Now.AddMinutes(5), after.RevokedAt);
    }

    [Fact]
    public async Task Revoke_by_token_works_for_consumed_and_for_expired_tokens_of_an_active_session()
    {
        // consumed (current token was rotated away)
        var consumed = await StartMobileAsync("store.revoke.consumed");
        Assert.IsType<RefreshRotationResult.Rotated>(await RotateAsync(consumed.Token, Now.AddMinutes(1)));
        var viaConsumed = await WithStoreAsync(st => st.RevokeSessionByRefreshTokenAsync(consumed.Token, App.SessionRevocationReason.Logout, Now.AddMinutes(2), Ct));
        Assert.Equal(consumed.SessionId, viaConsumed?.SessionId);
        Assert.NotNull((await SessionAsync(consumed.SessionId)).RevokedAt);

        // expired (but unconsumed) token
        var expired = await StartMobileAsync("store.revoke.expired");
        var viaExpired = await WithStoreAsync(st => st.RevokeSessionByRefreshTokenAsync(expired.Token, App.SessionRevocationReason.Logout, Now + Idle + TimeSpan.FromDays(1), Ct));
        Assert.Equal(expired.SessionId, viaExpired?.SessionId);
        Assert.NotNull((await SessionAsync(expired.SessionId)).RevokedAt);
    }

    [Fact]
    public async Task Revoke_by_token_is_not_an_oracle_unknown_and_malformed_return_null()
    {
        var s = await StartMobileAsync("store.revoke.oracle");
        foreach (var bad in new[] { RefreshTokenHasher.NewToken(), "", " ", new string('y', 600), "??", null! })
        {
            Assert.Null(await WithStoreAsync(st => st.RevokeSessionByRefreshTokenAsync(bad, App.SessionRevocationReason.Logout, Now, Ct)));
        }

        Assert.Null((await SessionAsync(s.SessionId)).RevokedAt);
    }

    [Fact]
    public async Task Revoke_session_is_idempotent_records_the_actor_and_marks_unconsumed_tokens_consumed()
    {
        var s = await StartMobileAsync("store.revoke.session");
        var extra = await WithStoreAsync(st => st.IssueRefreshTokenAsync(s.SessionId, Now, Now + Idle, Ct)); // two live tokens
        Assert.NotEqual(s.Token, extra.Token);
        var actor = Guid.NewGuid();
        await ExecAsync(c => AuthTestData.AddUserAsync(c, "store.revoke.actor", ct: Ct));
        await using (var c = Db.CreateContext())
        {
            actor = (await c.Users.AsNoTracking().SingleAsync(u => u.UserName == "store.revoke.actor", Ct)).Id;
        }

        Assert.True(await WithStoreAsync(st => st.RevokeSessionAsync(s.SessionId, App.SessionRevocationReason.AdminRevoked, actor, Now.AddMinutes(3), Ct)));
        Assert.False(await WithStoreAsync(st => st.RevokeSessionAsync(s.SessionId, App.SessionRevocationReason.Logout, null, Now.AddMinutes(4), Ct)));
        Assert.False(await WithStoreAsync(st => st.RevokeSessionAsync(Guid.NewGuid(), App.SessionRevocationReason.Logout, null, Now, Ct)));

        var session = await SessionAsync(s.SessionId);
        Assert.Equal(Ent.SessionRevocationReason.AdminRevoked, session.RevokedReason);
        Assert.Equal(actor, session.RevokedByUserId);
        Assert.Equal(Now.AddMinutes(3), session.RevokedAt);
        var tokens = await TokensAsync(s.SessionId);
        Assert.Equal(2, tokens.Count);
        Assert.All(tokens, t => Assert.Equal(Now.AddMinutes(3), t.ConsumedAt));
        Assert.IsType<RefreshRotationResult.Invalid>(await RotateAsync(s.Token, Now.AddMinutes(5)));
    }

    [Fact]
    public async Task Revoke_all_sessions_of_user_counts_only_this_calls_revocations_and_spares_other_users()
    {
        var a1 = await StartMobileAsync("store.all.a");
        Guid userId = a1.UserId;
        Guid a2, a3;
        await using (var ctx = Db.CreateContext())
        {
            var store = new AuthSessionStore(ctx);
            a2 = await store.CreateSessionAsync(new NewAuthSession(userId, App.AuthChannel.Web, null, null, Now, Now.AddHours(8), Now.AddHours(12), "test-stamp"), Ct);
            a3 = await store.CreateSessionAsync(new NewAuthSession(userId, App.AuthChannel.Mobile, null, null, Now, Now + Idle, Now.AddDays(30), "test-stamp"), Ct);
            await store.IssueRefreshTokenAsync(a3, Now, Now + Idle, Ct);
        }

        await WithStoreAsync(st => st.RevokeSessionAsync(a3, App.SessionRevocationReason.Logout, null, Now.AddMinutes(1), Ct)); // already revoked
        var other = await StartMobileAsync("store.all.other");

        var count = await WithStoreAsync(st => st.RevokeAllSessionsOfUserAsync(userId, App.SessionRevocationReason.PasswordChanged, null, Now.AddMinutes(2), Ct));

        Assert.Equal(2, count); // a1 and a2; a3 was already revoked
        var s1 = await SessionAsync(a1.SessionId);
        var s2 = await SessionAsync(a2);
        var s3 = await SessionAsync(a3);
        Assert.Equal(Ent.SessionRevocationReason.PasswordChanged, s1.RevokedReason);
        Assert.Equal(Ent.SessionRevocationReason.PasswordChanged, s2.RevokedReason);
        Assert.Equal(Ent.SessionRevocationReason.Logout, s3.RevokedReason); // first reason wins
        Assert.All(await TokensAsync(a1.SessionId), t => Assert.NotNull(t.ConsumedAt));
        Assert.Null((await SessionAsync(other.SessionId)).RevokedAt);
        Assert.All(await TokensAsync(other.SessionId), t => Assert.Null(t.ConsumedAt));

        Assert.Equal(0, await WithStoreAsync(st => st.RevokeAllSessionsOfUserAsync(userId, App.SessionRevocationReason.PasswordChanged, null, Now.AddMinutes(3), Ct)));
        Assert.Equal(0, await WithStoreAsync(st => st.RevokeAllSessionsOfUserAsync(Guid.NewGuid(), App.SessionRevocationReason.PasswordChanged, null, Now, Ct)));
    }
}
