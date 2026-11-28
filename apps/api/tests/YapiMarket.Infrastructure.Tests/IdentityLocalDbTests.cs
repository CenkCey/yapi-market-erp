using System.Data;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// ADR-038 identity/session persistence against throwaway LocalDB databases (ADR-016). Since the EnableReadCommittedSnapshot
/// migration (ADR-011) every database created by the fixture runs under READ_COMMITTED_SNAPSHOT ON, like production.
/// Every database is dropped by <c>await using</c>.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class IdentityLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static DateTimeOffset Now => AuthTestData.Now;

    // ---------- migration ----------

    [Fact]
    public async Task Migrating_an_empty_database_creates_catalog_and_identity_tables()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();

        Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));
        var applied = (await ctx.Database.GetAppliedMigrationsAsync(Ct)).ToArray();
        Assert.Contains(applied, m => m.EndsWith("_InitialCatalog"));
        Assert.Contains(applied, m => m.EndsWith("_AddIdentityAndSessions"));

        var tables = (await Scalars<string>(db, "SELECT name FROM sys.tables WHERE name <> N'__EFMigrationsHistory'")).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(ExpectedSchema.Tables, tables);
    }

    [Fact]
    public async Task Roles_are_seeded_exactly_once_with_fixed_ids_and_stay_so_after_re_migrate_and_idempotent_script()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();

        await AssertRolesSeeded(ctx);

        await ctx.Database.MigrateAsync(Ct); // nothing pending: no-op
        await AssertRolesSeeded(ctx);

        // The idempotent review script (what an operator would run) must also be a no-op on an up-to-date database.
        var script = ctx.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);
        var batches = System.Text.RegularExpressions.Regex.Split(script, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Where(b => !string.IsNullOrWhiteSpace(b));
        await using var conn = new SqlConnection(db.ConnectionString);
        await conn.OpenAsync(Ct);
        foreach (var batch in batches)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = batch;
            await cmd.ExecuteNonQueryAsync(Ct);
        }

        await AssertRolesSeeded(ctx);
    }

    private static async Task AssertRolesSeeded(YapiMarketDbContext ctx)
    {
        var roles = await ctx.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync(Ct);
        Assert.Equal(5, roles.Count);
        foreach (var (id, name) in AppRoles.All)
        {
            var role = Assert.Single(roles, r => r.Id == id);
            Assert.Equal(name, role.Name);
            Assert.Equal(name.ToUpperInvariant(), role.NormalizedName);
            Assert.Equal(id.ToString("D"), role.ConcurrencyStamp);
        }
    }

    // ---------- users ----------

    [Fact]
    public async Task User_round_trips_with_turkish_display_name_and_inactive_flag_is_not_replaced_by_default()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using (var ctx = db.CreateContext())
        {
            var u = await AuthTestData.AddUserAsync(ctx, "ayse.yilmaz", isActive: false, ct: Ct);
            u.DisplayName = "Ayşe Yılmaz İŞÇİ";
            u.DeactivatedAt = Now;
            await ctx.SaveChangesAsync(Ct);
        }

        await using var read = db.CreateContext();
        var user = await read.Users.AsNoTracking().SingleAsync(Ct);
        Assert.False(user.IsActive);
        Assert.Equal("Ayşe Yılmaz İŞÇİ", user.DisplayName);
        Assert.Equal(Now, user.DeactivatedAt);
    }

    [Fact]
    public async Task Raw_insert_without_IsActive_defaults_to_active()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        await ctx.Database.ExecuteSqlRawAsync(
            "INSERT INTO Users (Id, UserName, NormalizedUserName, DisplayName, CreatedAt, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) " +
            "VALUES (NEWID(), N'raw.user', N'RAW.USER', N'Raw', SYSDATETIMEOFFSET(), 0, 0, 0, 1, 0)", Ct);
        Assert.True(await ctx.Users.AsNoTracking().Select(u => u.IsActive).SingleAsync(Ct));
    }

    [Fact]
    public async Task Duplicate_normalized_user_name_is_rejected_case_insensitively()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        await AuthTestData.AddUserAsync(ctx, "dup.user", ct: Ct);

        var second = new AppUser { Id = Guid.NewGuid(), UserName = "dup.user2", NormalizedUserName = "DUP.USER", DisplayName = "x", CreatedAt = Now };
        ctx.Users.Add(second);
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync(Ct));
        Assert.Contains("IX_Users_NormalizedUserName", ex.InnerException!.Message);
    }

    [Fact]
    public async Task Email_is_optional_and_duplicates_are_allowed()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var a = await AuthTestData.AddUserAsync(ctx, "mail.a", ct: Ct);
        var b = await AuthTestData.AddUserAsync(ctx, "mail.b", ct: Ct);
        await AuthTestData.AddUserAsync(ctx, "mail.none", ct: Ct);
        a.Email = b.Email = "same@example.test";
        a.NormalizedEmail = b.NormalizedEmail = "SAME@EXAMPLE.TEST";
        await ctx.SaveChangesAsync(Ct);
        Assert.Equal(3, await ctx.Users.CountAsync(Ct));
    }

    [Theory]
    [InlineData("Upper.Case")]   // upper-case
    [InlineData("ayşe")]         // non-ASCII
    [InlineData("with space")]
    [InlineData("semi;colon")]
    [InlineData("at@sign")]
    [InlineData("")]
    [InlineData("a+b")]
    [InlineData("a,b")]
    [InlineData("a/b")]
    [InlineData("a:b")]
    [InlineData("a[b")]
    [InlineData("a]b")]
    [InlineData("a^b")]
    [InlineData("a`b")]
    [InlineData("a{b")]
    [InlineData("a~b")]
    [InlineData("a=b")]
    public async Task User_name_check_constraint_rejects_invalid_names(string userName)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var ex = await Assert.ThrowsAsync<SqlException>(() => InsertRawUser(ctx, userName));
        Assert.Equal(547, ex.Number);
        Assert.Contains("CK_Users_UserName_Format", ex.Message);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("user.name_1-x")]
    [InlineData("0123456789")]
    [InlineData("a-b_c.d")]
    [InlineData("-leading")]
    [InlineData("z9")]
    public async Task User_name_check_constraint_accepts_valid_names(string userName)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        Assert.Equal(1, await InsertRawUser(ctx, userName));
    }

    [Fact]
    public async Task User_name_longer_than_64_chars_is_rejected()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var ex = await Assert.ThrowsAsync<SqlException>(() => InsertRawUser(ctx, new string('a', 65)));
        Assert.Equal(2628, ex.Number); // string or binary data would be truncated
        Assert.Equal(1, await InsertRawUser(ctx, new string('b', 64)));
    }

    private static Task<int> InsertRawUser(YapiMarketDbContext ctx, string userName) =>
        ctx.Database.ExecuteSqlRawAsync(
            "INSERT INTO Users (Id, UserName, NormalizedUserName, DisplayName, CreatedAt, IsActive, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) " +
            "VALUES (NEWID(), {0}, {1}, N'x', SYSDATETIMEOFFSET(), 1, 0, 0, 0, 1, 0)",
            new object[] { userName, userName.ToUpperInvariant() }, Ct);

    // ---------- roles / foreign keys ----------

    [Fact]
    public async Task User_role_assignment_works_cascades_with_user_and_restricts_role_delete()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "role.user", ct: Ct);
        ctx.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = AppRoles.ShelfId });
        ctx.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = AppRoles.SalesId });
        await ctx.SaveChangesAsync(Ct);

        // duplicate assignment: PK violation
        ctx.ChangeTracker.Clear();
        var dup = await Assert.ThrowsAsync<SqlException>(() => ctx.Database.ExecuteSqlRawAsync(
            "INSERT INTO UserRoles (UserId, RoleId) VALUES ({0}, {1})", new object[] { user.Id, AppRoles.ShelfId }, Ct));
        Assert.Contains("PK_UserRoles", dup.Message);

        // a role in use cannot be deleted (Restrict)
        var ex = await Assert.ThrowsAsync<SqlException>(
            () => ctx.Database.ExecuteSqlRawAsync("DELETE FROM Roles WHERE Name = N'Shelf'", Ct));
        Assert.Equal(547, ex.Number);

        // deleting a user without sessions removes its assignments (Cascade)
        await ctx.Database.ExecuteSqlRawAsync("DELETE FROM Users", Ct);
        Assert.Equal(0, await ctx.UserRoles.CountAsync(Ct));
        Assert.Equal(5, await ctx.Roles.CountAsync(Ct));
    }

    [Fact]
    public async Task User_with_sessions_cannot_be_deleted()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "has.session", ct: Ct);
        await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);

        var ex = await Assert.ThrowsAsync<SqlException>(
            () => ctx.Database.ExecuteSqlRawAsync("DELETE FROM Users WHERE UserName = N'has.session'", Ct));
        Assert.Equal(547, ex.Number);
        Assert.Contains("FK_AuthSessions_Users_UserId", ex.Message);
    }

    [Fact]
    public async Task User_who_revoked_a_session_cannot_be_deleted()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "target", ct: Ct);
        var admin = await AuthTestData.AddUserAsync(ctx, "admin", ct: Ct);
        var session = await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);
        await RefreshTokenPersistence.RevokeSessionAsync(ctx, session.Id, SessionRevocationReason.AdminRevoked, Now, admin.Id, Ct);

        var ex = await Assert.ThrowsAsync<SqlException>(
            () => ctx.Database.ExecuteSqlRawAsync("DELETE FROM Users WHERE UserName = N'admin'", Ct));
        Assert.Equal(547, ex.Number);
        Assert.Contains("FK_AuthSessions_Users_RevokedByUserId", ex.Message);
    }

    [Fact]
    public async Task Session_with_refresh_tokens_cannot_be_deleted_and_token_chain_reference_is_restricted()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "chain.user", ct: Ct);
        var session = await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);
        var (first, _) = await AuthTestData.AddRefreshTokenAsync(ctx, session.Id, ct: Ct);
        var (second, _) = await AuthTestData.AddRefreshTokenAsync(ctx, session.Id, ct: Ct);
        first.ReplacedById = second.Id;
        await ctx.SaveChangesAsync(Ct);

        var ex1 = await Assert.ThrowsAsync<SqlException>(
            () => ctx.Database.ExecuteSqlRawAsync("DELETE FROM AuthSessions", Ct));
        Assert.Equal(547, ex1.Number);

        var ex2 = await Assert.ThrowsAsync<SqlException>(
            () => ctx.Database.ExecuteSqlRawAsync("DELETE FROM RefreshTokens WHERE Id = {0}", new object[] { second.Id }, Ct));
        Assert.Equal(547, ex2.Number);
    }

    [Fact]
    public async Task Refresh_token_with_unknown_session_is_rejected()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        ctx.RefreshTokens.Add(new RefreshToken
        {
            SessionId = Guid.NewGuid(),
            TokenHash = RefreshTokenHasher.Hash("x"),
            IssuedAt = Now,
            ExpiresAt = Now.AddDays(1),
        });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync(Ct));
        Assert.IsType<SqlException>(ex.InnerException);
        Assert.Equal(547, ((SqlException)ex.InnerException!).Number);
    }

    // ---------- auth session ----------

    [Fact]
    public async Task Session_round_trips_with_enums_as_tinyint_and_text()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        Guid sid;
        await using (var ctx = db.CreateContext())
        {
            var user = await AuthTestData.AddUserAsync(ctx, "sess.user", ct: Ct);
            var s = await AuthTestData.AddSessionAsync(ctx, user.Id, AuthChannel.Web, Ct);
            sid = s.Id;
            s.DeviceLabel = "Tezgah PC";
            s.CreatedIp = "2001:0db8:85a3:0000:0000:8a2e:0370:7334";
            await ctx.SaveChangesAsync(Ct);
            await RefreshTokenPersistence.RevokeSessionAsync(ctx, sid, SessionRevocationReason.PasswordChanged, Now.AddMinutes(1), ct: Ct);
        }

        await using (var read = db.CreateContext())
        {
            var s = await read.AuthSessions.AsNoTracking().SingleAsync(x => x.Id == sid, Ct);
            Assert.Equal(AuthChannel.Web, s.Channel);
            Assert.Equal("Tezgah PC", s.DeviceLabel);
            Assert.Equal(SessionRevocationReason.PasswordChanged, s.RevokedReason);
            Assert.Equal(Now.AddMinutes(1), s.RevokedAt);
            Assert.Equal(8, s.RowVersion.Length);
        }

        Assert.Equal((byte)1, (await Scalars<byte>(db, "SELECT Channel FROM AuthSessions")).Single());
        Assert.Equal("PasswordChanged", (await Scalars<string>(db, "SELECT RevokedReason FROM AuthSessions")).Single());
    }

    [Fact]
    public async Task Session_check_constraints_reject_bad_channel_reason_and_half_revocation()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "chk.user", ct: Ct);
        var session = await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);

        var bad = await Assert.ThrowsAsync<SqlException>(() => ctx.Database.ExecuteSqlRawAsync(
            "UPDATE AuthSessions SET Channel = 3 WHERE Id = {0}", new object[] { session.Id }, Ct));
        Assert.Contains("CK_AuthSessions_Channel", bad.Message);

        var reason = await Assert.ThrowsAsync<SqlException>(() => ctx.Database.ExecuteSqlRawAsync(
            "UPDATE AuthSessions SET RevokedAt = SYSDATETIMEOFFSET(), RevokedReason = 'Whatever' WHERE Id = {0}", new object[] { session.Id }, Ct));
        Assert.Contains("CK_AuthSessions_RevokedReason", reason.Message);

        var half = await Assert.ThrowsAsync<SqlException>(() => ctx.Database.ExecuteSqlRawAsync(
            "UPDATE AuthSessions SET RevokedAt = SYSDATETIMEOFFSET() WHERE Id = {0}", new object[] { session.Id }, Ct));
        Assert.Contains("CK_AuthSessions_Revocation_Consistent", half.Message);
    }

    [Fact]
    public async Task Stale_session_write_hits_rowversion_concurrency_check()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var setup = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(setup, "rv.user", ct: Ct);
        var sid = (await AuthTestData.AddSessionAsync(setup, user.Id, ct: Ct)).Id;

        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var sa = await a.AuthSessions.SingleAsync(s => s.Id == sid, Ct);
        var sb = await b.AuthSessions.SingleAsync(s => s.Id == sid, Ct);
        sa.LastSeenAt = Now.AddMinutes(1);
        await a.SaveChangesAsync(Ct);
        sb.LastSeenAt = Now.AddMinutes(2);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Active_session_index_is_filtered_on_RevokedAt_null()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var def = (await Scalars<string>(db,
            "SELECT filter_definition FROM sys.indexes WHERE name = N'IX_AuthSessions_UserId_Active'")).Single();
        Assert.Equal("([RevokedAt] IS NULL)", def);
        Assert.Single(await Scalars<string>(db, "SELECT name FROM sys.indexes WHERE name = N'IX_AuthSessions_IdleExpiresAt'"));
    }

    // ---------- refresh tokens (T6) ----------

    [Fact]
    public async Task Refresh_token_row_stores_only_the_32_byte_hash_and_the_plaintext_appears_nowhere()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        string plaintext;
        await using (var ctx = db.CreateContext())
        {
            var user = await AuthTestData.AddUserAsync(ctx, "t6.user", ct: Ct);
            var session = await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);
            (_, plaintext) = await AuthTestData.AddRefreshTokenAsync(ctx, session.Id, ct: Ct);
        }

        // Schema level: no character column exists on the table at all.
        var columnTypes = await Scalars<string>(db,
            "SELECT t.name FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE c.object_id = OBJECT_ID(N'dbo.RefreshTokens')");
        Assert.DoesNotContain(columnTypes, t => t.Contains("char") || t.Contains("text") || t == "xml");

        // Data level: the stored hash is exactly SHA-256(plaintext) and nothing in the serialised row contains the token.
        await using var conn = new SqlConnection(db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT TokenHash, DATALENGTH(TokenHash), (SELECT * FROM RefreshTokens FOR JSON PATH) FROM RefreshTokens";
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        var stored = (byte[])r[0];
        Assert.Equal(32, stored.Length);
        Assert.Equal(32, r.GetInt32(1));
        Assert.Equal(RefreshTokenHasher.Hash(plaintext), stored);
        Assert.DoesNotContain(plaintext, r.GetString(2));
        Assert.False(ContainsSubsequence(stored, Encoding.UTF8.GetBytes(plaintext)));
        Assert.False(ContainsSubsequence(stored, Convert.FromBase64String(plaintext.Replace('-', '+').Replace('_', '/') + "=")));
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle) =>
        haystack.AsSpan().IndexOf(needle) >= 0;

    [Fact]
    public async Task Duplicate_token_hash_is_rejected()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "dup.hash", ct: Ct);
        var session = await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);
        var (first, _) = await AuthTestData.AddRefreshTokenAsync(ctx, session.Id, ct: Ct);

        ctx.RefreshTokens.Add(new RefreshToken
        {
            SessionId = session.Id,
            TokenHash = first.TokenHash.ToArray(),
            IssuedAt = Now,
            ExpiresAt = Now.AddDays(1),
        });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync(Ct));
        Assert.IsType<SqlException>(ex.InnerException);
        Assert.Contains("IX_RefreshTokens_TokenHash", ex.InnerException!.Message);
    }

    // ---------- conditional consume (T4/T5) ----------

    [Fact]
    public async Task Consume_returns_the_row_once_and_marks_it_consumed()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "c1.user", ct: Ct);
        var session = await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);
        var (row, plaintext) = await AuthTestData.AddRefreshTokenAsync(ctx, session.Id, ct: Ct);
        var hash = RefreshTokenHasher.Hash(plaintext);

        var consumed = await RefreshTokenPersistence.TryConsumeAsync(ctx, hash, Now.AddMinutes(5), Ct);
        Assert.NotNull(consumed);
        Assert.Equal(row.Id, consumed.Id);
        Assert.Equal(session.Id, consumed.SessionId);
        Assert.Equal(Now, consumed.IssuedAt);
        Assert.Equal(Now.AddDays(7), consumed.ExpiresAt);
        Assert.Equal(Now.AddMinutes(5), consumed.ConsumedAt);

        Assert.Null(await RefreshTokenPersistence.TryConsumeAsync(ctx, hash, Now.AddMinutes(6), Ct)); // reuse
        var stored = await ctx.RefreshTokens.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(Now.AddMinutes(5), stored.ConsumedAt); // first consumption time is preserved
    }

    [Fact]
    public async Task Expired_unknown_and_boundary_tokens_cannot_be_consumed()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "c2.user", ct: Ct);
        var session = await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);
        var (_, expired) = await AuthTestData.AddRefreshTokenAsync(ctx, session.Id, Now.AddHours(1), Ct);

        Assert.Null(await RefreshTokenPersistence.TryConsumeAsync(ctx, RefreshTokenHasher.Hash(expired), Now.AddHours(2), Ct));
        Assert.Null(await RefreshTokenPersistence.TryConsumeAsync(ctx, RefreshTokenHasher.Hash(expired), Now.AddHours(1), Ct)); // ExpiresAt > now is strict
        Assert.Null(await RefreshTokenPersistence.TryConsumeAsync(ctx, RefreshTokenHasher.Hash("never-issued"), Now, Ct));
        Assert.Null((await ctx.RefreshTokens.AsNoTracking().SingleAsync(Ct)).ConsumedAt);

        // one tick before expiry still works
        Assert.NotNull(await RefreshTokenPersistence.TryConsumeAsync(ctx, RefreshTokenHasher.Hash(expired), Now.AddHours(1).AddTicks(-1), Ct));
    }

    [Fact]
    public async Task Consume_takes_part_in_the_ambient_transaction_and_can_be_rolled_back()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "c3.user", ct: Ct);
        var session = await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);
        var (_, plaintext) = await AuthTestData.AddRefreshTokenAsync(ctx, session.Id, ct: Ct);
        var hash = RefreshTokenHasher.Hash(plaintext);

        var strategy = ctx.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await ctx.Database.BeginTransactionAsync(Ct);
            Assert.NotNull(await RefreshTokenPersistence.TryConsumeAsync(ctx, hash, Now, Ct));
            await tx.RollbackAsync(Ct);
        });
        Assert.Null((await ctx.RefreshTokens.AsNoTracking().SingleAsync(Ct)).ConsumedAt);

        // rotation unit: consume + insert replacement + link, committed together
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await ctx.Database.BeginTransactionAsync(Ct);
            var consumed = await RefreshTokenPersistence.TryConsumeAsync(ctx, hash, Now, Ct);
            Assert.NotNull(consumed);
            var next = new RefreshToken
            {
                SessionId = consumed.SessionId,
                TokenHash = RefreshTokenHasher.Hash(RefreshTokenHasher.NewToken()),
                IssuedAt = Now,
                ExpiresAt = Now.AddDays(7),
            };
            ctx.RefreshTokens.Add(next);
            await ctx.SaveChangesAsync(Ct);
            await ctx.RefreshTokens.Where(t => t.Id == consumed.Id).ExecuteUpdateAsync(u => u.SetProperty(t => t.ReplacedById, next.Id), Ct);
            await tx.CommitAsync(Ct);
        });
        var rows = await ctx.RefreshTokens.AsNoTracking().OrderBy(t => t.Id).ToListAsync(Ct);
        Assert.Equal(2, rows.Count);
        Assert.NotNull(rows[0].ConsumedAt);
        Assert.Equal(rows[1].Id, rows[0].ReplacedById);
        Assert.Null(rows[1].ConsumedAt);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(10)]
    public async Task Parallel_consume_of_the_same_token_has_exactly_one_winner_under_RCSI(int parallelism)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        Assert.Equal(1, (await Scalars<byte>(db, "SELECT CAST(is_read_committed_snapshot_on AS tinyint) FROM sys.databases WHERE name = DB_NAME()")).Single());

        const int rounds = 5;
        for (var round = 0; round < rounds; round++)
        {
            string plaintext;
            await using (var setup = db.CreateContext())
            {
                var user = await AuthTestData.AddUserAsync(setup, $"race.{parallelism}.{round}", ct: Ct);
                var session = await AuthTestData.AddSessionAsync(setup, user.Id, ct: Ct);
                (_, plaintext) = await AuthTestData.AddRefreshTokenAsync(setup, session.Id, ct: Ct);
            }

            var hash = RefreshTokenHasher.Hash(plaintext);
            using var gate = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(0, parallelism).Select(_ => Task.Run(async () =>
            {
                await using var ctx = db.CreateContext(); // own context => own pooled connection
                await ctx.Database.OpenConnectionAsync(Ct); // connect before the gate so all callers fire together
                gate.Wait(Ct);
                return await RefreshTokenPersistence.TryConsumeAsync(ctx, hash, Now.AddMinutes(1), Ct);
            }, Ct)).ToArray();
            gate.Set();
            var results = await Task.WhenAll(tasks);

            Assert.Equal(1, results.Count(r => r is not null));
            Assert.Equal(parallelism - 1, results.Count(r => r is null));
        }

        // exactly one consumption per token; no token consumed twice
        Assert.Equal(rounds, (await Scalars<int>(db, "SELECT COUNT(*) FROM RefreshTokens WHERE ConsumedAt IS NOT NULL")).Single());
    }

    [Fact]
    public async Task Parallel_consume_is_also_exclusive_without_RCSI()
    {
        // Same guarantee on the default (locking read committed) setting, so the primitive does not depend on RCSI being present.
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await RcsiTestHelper.SetReadCommittedSnapshotAsync(db, on: false, Ct); // throwaway DB only: locking read committed
        string plaintext;
        await using (var setup = db.CreateContext())
        {
            var user = await AuthTestData.AddUserAsync(setup, "race.norcsi", ct: Ct);
            var session = await AuthTestData.AddSessionAsync(setup, user.Id, ct: Ct);
            (_, plaintext) = await AuthTestData.AddRefreshTokenAsync(setup, session.Id, ct: Ct);
        }

        var hash = RefreshTokenHasher.Hash(plaintext);
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(async () =>
        {
            await using var ctx = db.CreateContext();
            return await RefreshTokenPersistence.TryConsumeAsync(ctx, hash, Now.AddMinutes(1), Ct);
        }, Ct)));
        Assert.Equal(1, results.Count(r => r is not null));
    }

    // ---------- revoke ----------

    [Fact]
    public async Task Revoke_sets_session_fields_consumes_the_family_and_keeps_the_first_reason()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "rev.user", ct: Ct);
        var other = await AuthTestData.AddUserAsync(ctx, "rev.other", ct: Ct);
        var session = await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);
        var untouched = await AuthTestData.AddSessionAsync(ctx, other.Id, ct: Ct);
        var (_, live) = await AuthTestData.AddRefreshTokenAsync(ctx, session.Id, ct: Ct);
        await AuthTestData.AddRefreshTokenAsync(ctx, untouched.Id, ct: Ct);
        var before = (await ctx.AuthSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id, Ct)).RowVersion;

        Assert.True(await RefreshTokenPersistence.RevokeSessionAsync(ctx, session.Id, SessionRevocationReason.TokenReuse, Now.AddMinutes(3), ct: Ct));

        var s = await ctx.AuthSessions.AsNoTracking().SingleAsync(x => x.Id == session.Id, Ct);
        Assert.Equal(Now.AddMinutes(3), s.RevokedAt);
        Assert.Equal(SessionRevocationReason.TokenReuse, s.RevokedReason);
        Assert.Null(s.RevokedByUserId);
        Assert.NotEqual(before, s.RowVersion);

        // the family's live token can no longer be exchanged, even by a caller that forgets to check the session
        Assert.Null(await RefreshTokenPersistence.TryConsumeAsync(ctx, RefreshTokenHasher.Hash(live), Now.AddMinutes(4), Ct));

        // another session is untouched
        var o = await ctx.AuthSessions.AsNoTracking().SingleAsync(x => x.Id == untouched.Id, Ct);
        Assert.Null(o.RevokedAt);
        Assert.Equal(1, await ctx.RefreshTokens.CountAsync(t => t.SessionId == untouched.Id && t.ConsumedAt == null, Ct));

        // second revoke does not overwrite the first reason/time
        Assert.False(await RefreshTokenPersistence.RevokeSessionAsync(ctx, session.Id, SessionRevocationReason.Logout, Now.AddMinutes(9), ct: Ct));
        var again = await ctx.AuthSessions.AsNoTracking().SingleAsync(x => x.Id == session.Id, Ct);
        Assert.Equal(SessionRevocationReason.TokenReuse, again.RevokedReason);
        Assert.Equal(Now.AddMinutes(3), again.RevokedAt);

        // unknown session
        Assert.False(await RefreshTokenPersistence.RevokeSessionAsync(ctx, Guid.NewGuid(), SessionRevocationReason.Logout, Now, ct: Ct));
    }

    [Fact]
    public async Task Revoked_session_leaves_the_active_session_index_population()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, "idx.user", ct: Ct);
        var a = await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);
        await AuthTestData.AddSessionAsync(ctx, user.Id, ct: Ct);
        await RefreshTokenPersistence.RevokeSessionAsync(ctx, a.Id, SessionRevocationReason.Logout, Now, ct: Ct);
        Assert.Equal(1, await ctx.AuthSessions.CountAsync(s => s.UserId == user.Id && s.RevokedAt == null, Ct));
    }

    // ---------- helpers ----------

    private static async Task<List<T>> Scalars<T>(LocalDbTestDatabase db, string sql)
    {
        await using var conn = new SqlConnection(db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var list = new List<T>();
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        while (await r.ReadAsync(Ct))
        {
            list.Add(r.GetFieldValue<T>(0));
        }

        return list;
    }
}
