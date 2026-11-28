using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using YapiMarket.Infrastructure.Support;
using YapiMarket.Platform.Infrastructure;
using YapiMarket.TestSupport;

namespace YapiMarket.Platform.Tests;

/// <summary>
/// ADR-057 P3 S1: the platform stores run as a real restricted principal (a <c>WITHOUT LOGIN</c> database user that is a member of role
/// <c>YapiMarketPlatform</c>, created by the grants script in a THROWAWAY test database; YapiMarket_Dev is never touched). The context opens an unpooled
/// connection and executes <c>EXECUTE AS USER</c> on every open, so every statement of the stores is checked against the real grants.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class PlatformGrantsLocalDbTests
{
    private const string PlatformDbUser = "yapi_platform_s1";
    private const string RuntimeUser = "yapi_runtime_s1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ExecuteAsInterceptor(string user) : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"EXECUTE AS USER = '{user}'";
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"EXECUTE AS USER = '{user}'";
            cmd.ExecuteNonQuery();
        }
    }

    private sealed record Seeded(LocalDbTestDatabase Db, Guid CompanyUserId, Guid RequestId, Guid AgentId);

    private static string GrantsScript()
    {
        var path = Path.Combine(PlatformArchitectureTests.Root(), "ops", "db", "001_runtime_grants.sql");
        return File.ReadAllText(path).Replace("$(RuntimeUser)", RuntimeUser, StringComparison.Ordinal).Replace("$(PlatformUser)", PlatformDbUser, StringComparison.Ordinal);
    }

    private static async Task<Seeded> SeedAsync()
    {
        var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        try
        {
            return await SeedCoreAsync(db);
        }
        catch
        {
            await db.DisposeAsync(); // never leave a throwaway database behind
            throw;
        }
    }

    private static async Task<Seeded> SeedCoreAsync(LocalDbTestDatabase db)
    {
        Guid uid, rid;
        var aid = Guid.NewGuid();
        await using (var ctx = db.CreateContext())
        {
            uid = (await AuthTestData.AddUserAsync(ctx, "company.requester", ct: Ct)).Id;
            rid = Guid.NewGuid();
            ctx.Add(new SupportRequestRow
            {
                Id = rid, RequesterUserId = uid, RequesterDisplayName = "Ali Veli", RequesterRoles = "Manager", Category = "ERROR", Priority = "HIGH",
                Title = "Sayfa acilmiyor", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Route = "/stok/:id",
            });
            await ctx.SaveChangesAsync(Ct);
            ctx.Add(new SupportMessageRow { RequestId = rid, AuthorRealm = "COMPANY", AuthorUserId = uid, AuthorDisplayName = "Ali Veli", Body = "merhaba", CreatedAt = DateTimeOffset.UtcNow });
            ctx.Add(new SupportEventRow { RequestId = rid, EventType = "CREATED", ToStatus = "OPEN", ActorRealm = "COMPANY", ActorUserId = uid, ActorDisplayName = "Ali Veli", OccurredAt = DateTimeOffset.UtcNow });
            await ctx.SaveChangesAsync(Ct);
        }

        await StockDbChecks.ExecuteAsync(db.ConnectionString, $"CREATE USER [{RuntimeUser}] WITHOUT LOGIN; CREATE USER [{PlatformDbUser}] WITHOUT LOGIN", Ct);
        await StockDbChecks.ExecuteAsync(db.ConnectionString, GrantsScript(), Ct);
        return new Seeded(db, uid, rid, aid);
    }

    private static PlatformDbContext PlatformContext(LocalDbTestDatabase db, string user = PlatformDbUser) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseSqlServer(db.ConnectionString + ";Pooling=false")
            .AddInterceptors(new ExecuteAsInterceptor(user)).Options);

    private static async Task<SqlException> RefusedAsync(PlatformDbContext db, string sql) =>
        Assert.IsType<SqlException>(await Record.ExceptionAsync(() => db.Database.ExecuteSqlRawAsync(sql, Ct)));

    [Fact]
    public async Task Every_store_query_works_as_the_restricted_platform_principal_and_no_requester_id_is_ever_read()
    {
        var s = await SeedAsync();
        await using var _ = s.Db;
        var now = DateTimeOffset.UtcNow;

        await using (var db = PlatformContext(s.Db))
        {
            Assert.Equal(PlatformDbUser, await db.Database.SqlQueryRaw<string>("SELECT USER_NAME() AS [Value]").SingleAsync(Ct));
        }

        // the user the agent acts as (created through the real provisioner, as the CLI does)
        await using (var db = PlatformContext(s.Db))
        {
            var created = await PlatformAdminProvisioner.CreateAsync(db, "agent.one", "Destek Ajanı", "Very-Strong-Pw-2026!", now, iterationCount: 100_000, ct: Ct);
            var ok = Assert.IsType<PlatformAdminResult.Created>(created);
            Assert.IsType<PlatformAdminResult.UserNameTaken>(await PlatformAdminProvisioner.CreateAsync(db, "AGENT.ONE", "x", "Very-Strong-Pw-2026!", now, 100_000, Ct));

            var users = new PlatformUserStore(db);
            var found = await users.FindByNormalizedNameAsync("AGENT.ONE", Ct);
            Assert.NotNull(found);
            Assert.True(found.MustChangePassword);
            Assert.Equal("SupportAgent", found.Role);
            Assert.Equal(ok.UserId, found.Id);
            Assert.Equal(0, await db.Sessions.CountAsync(Ct));

            var store = new PlatformSupportStore(db);
            var list = await store.ListAsync(null, 10, Ct);
            var row = Assert.Single(list);
            Assert.Equal(s.RequestId, row.Id);
            Assert.Equal("Ali Veli", row.RequesterDisplayName);
            Assert.Single(await store.ListAsync("OPEN", 10, Ct));
            Assert.Empty(await store.ListAsync("CLOSED", 10, Ct));
            Assert.NotNull(await store.GetAsync(s.RequestId, Ct));
            Assert.Equal("merhaba", Assert.Single(await store.MessagesAsync(s.RequestId, Ct)).Body);
            Assert.Single(await store.EventsAsync(s.RequestId, Ct));

            await store.AddMessageAsync(new SupportMessageInsert { RequestId = s.RequestId, AuthorPlatformUserId = ok.UserId, AuthorDisplayName = "Destek Ajanı", Body = "Bakıyoruz", CreatedAt = now }, Ct);
            await store.AddEventAsync(new SupportEventInsert { RequestId = s.RequestId, EventType = "STATUS_CHANGED", FromStatus = "OPEN", ToStatus = "IN_PROGRESS", ActorPlatformUserId = ok.UserId, ActorDisplayName = "Destek Ajanı", OccurredAt = now }, Ct);
            Assert.Equal(1, await store.UpdateStatusAsync(s.RequestId, 1, "IN_PROGRESS", now, Ct));
            Assert.Equal(0, await store.UpdateStatusAsync(s.RequestId, 1, "RESOLVED", now, Ct)); // stale version: nothing changes

            var after = await store.GetAsync(s.RequestId, Ct);
            Assert.Equal("IN_PROGRESS", after!.Status);
            Assert.Equal(2, after.Version);
            Assert.Equal(2, (await store.MessagesAsync(s.RequestId, Ct)).Count);
            Assert.Equal("PLATFORM", (await store.MessagesAsync(s.RequestId, Ct))[1].AuthorRealm);
        }

        // what the base table really holds: the company columns are untouched by the platform writes
        await using var check = s.Db.CreateContext();
        var request = await check.SupportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(s.CompanyUserId, request.RequesterUserId);
        Assert.Equal("Sayfa acilmiyor", request.Title);
        Assert.Equal("HIGH", request.Priority);
    }

    [Fact]
    public async Task The_principal_check_passes_for_the_role_member_and_flags_every_other_principal()
    {
        var s = await SeedAsync();
        await using var _ = s.Db;
        await using (var db = PlatformContext(s.Db)) Assert.Empty(await PlatformPrincipalCheck.EvaluateAsync(db, Ct));
        await using (var db = PlatformContext(s.Db, RuntimeUser))
        {
            var problems = await PlatformPrincipalCheck.EvaluateAsync(db, Ct);
            Assert.Contains(problems, p => p.Contains("not a member of role YapiMarketPlatform", StringComparison.Ordinal));
        }

        await using (var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(s.Db.ConnectionString).Options))
        {
            Assert.NotEmpty(await PlatformPrincipalCheck.EvaluateAsync(db, Ct)); // dbo
        }
    }

    [Fact]
    public async Task The_auth_store_works_end_to_end_under_the_restricted_platform_principal()
    {
        var s = await SeedAsync();
        await using var _ = s.Db;
        var time = new FakeTime(DateTimeOffset.UtcNow);
        var options = new PlatformAuthOptions();
        var hasher = PlatformPasswordHashing.CreateHasher(100_000);
        await using var db = PlatformContext(s.Db);
        Assert.IsType<PlatformAdminResult.Created>(await PlatformAdminProvisioner.CreateAsync(db, "agent.grants", "Ajan", "Very-Strong-Pw-2026!", time.GetUtcNow(), 100_000, Ct));
        var store = new PlatformAuthStore(db, hasher, new PlatformDummyHash(hasher), options, time, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());

        Assert.Null(await store.VerifyCredentialsAsync("agent.grants", "Wrong-password-12", Ct));
        var user = await store.VerifyCredentialsAsync("agent.grants", "Very-Strong-Pw-2026!", Ct);
        Assert.NotNull(user);
        var session = await store.CreateSessionAsync(user, Ct);
        Assert.NotNull(await store.ValidateSessionAsync(session.SessionId, Ct));
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.NotNull(await store.ValidateSessionAsync(session.SessionId, Ct)); // touches LastSeenAt and IdleExpiresAt
        Assert.Equal(PlatformPasswordChange.Changed, (await store.ChangeOwnPasswordAsync(session, "Very-Strong-Pw-2026!", "Next-Strong-Pw-2027!", Ct)).Outcome);
        Assert.Null(await store.VerifyCredentialsAsync("agent.grants", "Very-Strong-Pw-2026!", Ct));
        Assert.Equal(1, await store.RevokeSessionAsync(session.SessionId, "Logout", Ct));
        Assert.Null(await store.ValidateSessionAsync(session.SessionId, Ct));
        Assert.Equal(0, await store.RevokeSessionAsync(session.SessionId, "Again", Ct)); // idempotent
    }

    [Fact]
    public async Task The_mfa_flow_works_under_the_restricted_principal_and_recovery_codes_and_challenges_cannot_be_deleted()
    {
        var s = await SeedAsync();
        await using var _ = s.Db;
        var time = new FakeTime(DateTimeOffset.UtcNow);
        var hasher = PlatformPasswordHashing.CreateHasher(100_000);
        await using var db = PlatformContext(s.Db);
        Assert.IsType<PlatformAdminResult.Created>(await PlatformAdminProvisioner.CreateAsync(db, "agent.mfa", "Ajan", "Very-Strong-Pw-2026!", time.GetUtcNow(), 100_000, Ct));
        var store = new PlatformAuthStore(db, hasher, new PlatformDummyHash(hasher), new PlatformAuthOptions(), time, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());

        var user = (await store.VerifyCredentialsAsync("agent.mfa", "Very-Strong-Pw-2026!", Ct))!;
        var session = await store.CreateSessionAsync(user, Ct);
        var start = await store.StartEnrollmentAsync(session, "Very-Strong-Pw-2026!", Ct);
        Assert.Equal(MfaEnrollmentOutcome.Ok, start.Outcome);
        var secret = PlatformTotp.Base32Decode(start.Start!.ManualKey)!;
        var confirm = await store.ConfirmEnrollmentAsync(session, PlatformTotp.Compute(secret, PlatformTotp.TimeStep(time.GetUtcNow())), Ct);
        Assert.Equal(MfaEnrollmentOutcome.Ok, confirm.Outcome);
        Assert.Equal(10, confirm.RecoveryCodes!.Count);

        time.Advance(TimeSpan.FromSeconds(60));
        var enrolled = (await store.VerifyCredentialsAsync("agent.mfa", "Very-Strong-Pw-2026!", Ct))!;
        Assert.True(enrolled.MfaEnabled);
        var challenge = await store.CreateChallengeAsync(enrolled, Ct);
        Assert.Equal(MfaVerifyOutcome.Success, (await store.VerifyMfaAsync(challenge, PlatformTotp.Compute(secret, PlatformTotp.TimeStep(time.GetUtcNow())), null, Ct)).Outcome);
        var second = await store.CreateChallengeAsync(enrolled, Ct);
        var recovery = PlatformTotp.NormalizeRecoveryCode(confirm.RecoveryCodes[0])!;
        Assert.Equal(MfaVerifyOutcome.Success, (await store.VerifyMfaAsync(second, null, recovery, Ct)).Outcome);
        var third = await store.CreateChallengeAsync(enrolled, Ct);
        Assert.Equal(MfaVerifyOutcome.InvalidCode, (await store.VerifyMfaAsync(third, null, recovery, Ct)).Outcome);

        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM [platform].[PlatformRecoveryCodes]", Ct));
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM [platform].[PlatformMfaChallenges]", Ct));
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("UPDATE [platform].[PlatformRecoveryCodes] SET [CodeHash] = [CodeHash]", Ct));
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("UPDATE [platform].[PlatformMfaChallenges] SET [ExpiresAt] = DATEADD(day, 1, [ExpiresAt])", Ct)); // only ConsumedAt and FailedAttempts are updatable
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("UPDATE [platform].[PlatformMfaChallenges] SET [UserSecurityStamp] = [UserSecurityStamp]", Ct));
        Assert.True(await db.Database.ExecuteSqlRawAsync("UPDATE [platform].[PlatformMfaChallenges] SET [FailedAttempts] = [FailedAttempts]", Ct) >= 0);
    }

    [Fact]
    public async Task The_company_runtime_principal_cannot_reach_the_platform_objects()
    {
        var s = await SeedAsync();
        await using var _ = s.Db;
        await using var db = PlatformContext(s.Db, RuntimeUser);
        Assert.Equal(RuntimeUser, await db.Database.SqlQueryRaw<string>("SELECT USER_NAME() AS [Value]").SingleAsync(Ct));
        foreach (var table in new[] { "platform.SupportRequestsView", "platform.SupportMessagesView", "platform.SupportEventsView", "platform.PlatformUsers", "platform.PlatformSessions" })
        {
            Assert.Equal(229, (await RefusedAsync(db, "SELECT COUNT(*) FROM " + table)).Number);
        }

        Assert.Equal(229, (await RefusedAsync(db, "INSERT INTO platform.PlatformSessions (Id) VALUES (NEWID())")).Number);
        Assert.Equal(230, (await RefusedAsync(db, $"UPDATE support.SupportRequests SET Title = N'x' WHERE Id = '{s.RequestId}'")).Number);
        Assert.Equal(229, (await RefusedAsync(db, "DELETE FROM support.SupportRequests")).Number);
    }

    [Fact]
    public async Task The_platform_principal_is_refused_everything_outside_its_grants_with_the_expected_errors()
    {
        var s = await SeedAsync();
        await using var _ = s.Db;
        await using var db = PlatformContext(s.Db);

        Assert.Equal(229, (await RefusedAsync(db, "SELECT COUNT(*) FROM dbo.Users")).Number);
        Assert.Equal(229, (await RefusedAsync(db, "SELECT COUNT(*) FROM dbo.StockMovements")).Number);
        Assert.Equal(229, (await RefusedAsync(db, "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory")).Number);
        Assert.Equal(230, (await RefusedAsync(db, "SELECT RequesterUserId FROM support.SupportRequests")).Number);
        Assert.Equal(230, (await RefusedAsync(db, "SELECT Body FROM support.SupportMessages")).Number);
        Assert.Equal(230, (await RefusedAsync(db, "SELECT AuthorUserId FROM support.SupportMessages")).Number);
        Assert.Equal(230, (await RefusedAsync(db, $"UPDATE support.SupportRequests SET Title = N'x' WHERE Id = '{s.RequestId}'")).Number);
        Assert.Equal(230, (await RefusedAsync(db, $"UPDATE support.SupportRequests SET RequesterUserId = NEWID() WHERE Id = '{s.RequestId}'")).Number);
        Assert.Equal(229, (await RefusedAsync(db, "DELETE FROM support.SupportRequests")).Number);
        Assert.Equal(50919, (await RefusedAsync(db,
            $"INSERT INTO support.SupportMessages (RequestId, AuthorRealm, AuthorUserId, AuthorPlatformUserId, AuthorDisplayName, Body, CreatedAt) VALUES ('{s.RequestId}', 'COMPANY', '{s.CompanyUserId}', NULL, 'forged', 'b', SYSUTCDATETIME())")).Number);
        Assert.Equal(50919, (await RefusedAsync(db,
            $"INSERT INTO support.SupportEvents (RequestId, EventType, ActorRealm, ActorUserId, ActorPlatformUserId, ActorDisplayName, OccurredAt) VALUES ('{s.RequestId}', 'X', 'COMPANY', '{s.CompanyUserId}', NULL, 'forged', SYSUTCDATETIME())")).Number);

        // the views and the platform tables work, a group-by over the view is just a view read
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM platform.SupportRequestsView").SingleAsync(Ct));

        await using var check = s.Db.CreateContext();
        Assert.Equal(1, await check.SupportMessages.CountAsync(Ct)); // the refused inserts wrote nothing
        Assert.Equal(1, await check.SupportEvents.CountAsync(Ct));
    }
}
