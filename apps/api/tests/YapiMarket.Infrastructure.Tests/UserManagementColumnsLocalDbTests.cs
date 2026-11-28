using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>ADR-055 S2 (migration AddUserManagementColumns): Users.AdminVersion / MustChangePassword, AuthSessions.UserSecurityStamp backfill.</summary>
[Trait("Category", "LocalDb")]
public sealed class UserManagementColumnsLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Model_maps_AdminVersion_as_concurrency_token_and_the_new_columns_as_required()
    {
        using var ctx = new YapiMarketDbContext(new DbContextOptionsBuilder<YapiMarketDbContext>().UseSqlServer("Server=.;Database=x").Options);
        var model = ctx.GetService<IDesignTimeModel>().Model;
        var user = model.FindEntityType(typeof(AppUser))!;
        var av = user.FindProperty(nameof(AppUser.AdminVersion))!;
        Assert.True(av.IsConcurrencyToken);
        Assert.Equal(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never, av.ValueGenerated);
        Assert.Null(user.FindProperty("RowVersion"));
        Assert.False(user.FindProperty(nameof(AppUser.MustChangePassword))!.IsNullable);
        Assert.False(model.FindEntityType(typeof(AuthSession))!.FindProperty(nameof(AuthSession.UserSecurityStamp))!.IsNullable);
    }

    [Fact]
    public async Task Stale_AdminVersion_is_a_concurrency_conflict()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var a = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(a, ct: Ct);
        await using var b = db.CreateContext();
        var other = await b.Users.SingleAsync(u => u.Id == user.Id, Ct);

        user.DisplayName = "first";
        user.AdminVersion++;
        await a.SaveChangesAsync(Ct);
        Assert.False(user.MustChangePassword);

        other.DisplayName = "second";
        other.AdminVersion++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Login_style_update_with_unchanged_AdminVersion_does_not_conflict()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var a = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(a, ct: Ct);
        await using var b = db.CreateContext();
        var other = await b.Users.SingleAsync(u => u.Id == user.Id, Ct);

        user.AccessFailedCount = 3; // login bookkeeping
        await a.SaveChangesAsync(Ct);

        other.AccessFailedCount = 4;
        await b.SaveChangesAsync(Ct);
        Assert.Equal(0, other.AdminVersion);
    }

    [Fact]
    public async Task Migration_on_an_empty_database_at_the_previous_migration_applies()
    {
        await using var db = await LocalDbTestDatabase.CreateAtMigrationAsync("20261126122535_AddAuditEvents", Ct);
        await using var ctx = db.CreateContext();
        await ctx.Database.MigrateAsync(Ct);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.AuthSessions", Ct));
    }

    [Fact]
    public async Task Migration_on_a_populated_database_backfills_session_stamps_and_defaults_the_user_columns()
    {
        await using var db = await LocalDbTestDatabase.CreateAtMigrationAsync("20261126122535_AddAuditEvents", Ct);
        var cs = db.ConnectionString;
        var (u1, u2, s1, s2) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        const string cols = "(Id, UserName, NormalizedUserName, DisplayName, IsActive, CreatedAt, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount, SecurityStamp)";
        await StockDbChecks.ExecuteAsync(cs,
            $"INSERT INTO dbo.Users {cols} VALUES ('{u1}', 'a', 'A', 'A', 1, SYSUTCDATETIME(), 0, 0, 0, 1, 0, N'stamp-a'), ('{u2}', 'b', 'B', 'B', 1, SYSUTCDATETIME(), 0, 0, 0, 1, 0, NULL);" +
            "INSERT INTO dbo.AuthSessions (Id, UserId, Channel, CreatedAt, LastSeenAt, IdleExpiresAt) VALUES " +
            $"('{s1}', '{u1}', 1, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME()), ('{s2}', '{u2}', 2, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());", Ct);

        await using var ctx = db.CreateContext();
        await ctx.Database.MigrateAsync(Ct);

        Assert.Equal("stamp-a", await StockDbChecks.ScalarAsync<string>(cs, $"SELECT UserSecurityStamp FROM dbo.AuthSessions WHERE Id = '{s1}'", Ct));
        Assert.Equal("", await StockDbChecks.ScalarAsync<string>(cs, $"SELECT UserSecurityStamp FROM dbo.AuthSessions WHERE Id = '{s2}'", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.Users WHERE MustChangePassword <> 0", Ct));
        Assert.Equal("NO", await StockDbChecks.ScalarAsync<string>(cs, "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = 'AuthSessions' AND COLUMN_NAME = 'UserSecurityStamp'", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.Users WHERE AdminVersion <> 0", Ct));
    }
}
