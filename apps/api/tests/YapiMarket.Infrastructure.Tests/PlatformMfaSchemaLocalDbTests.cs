using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Infrastructure.Support;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>ADR-057 P3 (migration AddPlatformMfa, grants v15): CHECK, unique index, use-once trigger (50921), guarded Down (50922) and platform principal grants.</summary>
[Trait("Category", "LocalDb")]
public sealed class PlatformMfaSchemaLocalDbTests
{
    private const string RuntimeUser = "yapi_mfa_runtime";
    private const string PlatformUser = "yapi_mfa_platform";
    private const string PreviousMigrationId = "20261127124730_AddSupportPriorityEvent";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PlatformUserRow NewUser() => new()
    {
        Id = Guid.NewGuid(), UserName = "agent", NormalizedUserName = "AGENT", DisplayName = "Agent", PasswordHash = "h", SecurityStamp = "s", CreatedAt = DateTimeOffset.UtcNow,
    };

    private static async Task<SqlException> RefusedAsync(string cs, string sql) =>
        await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(cs, sql, Ct));

    private static string Hash(int n) => "0x" + n.ToString("X2").PadRight(64, '0');

    [Fact]
    public async Task Check_unique_index_and_use_once_trigger()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var user = NewUser();
        await using (var ctx = db.CreateContext())
        {
            ctx.Add(user);
            await ctx.SaveChangesAsync(Ct);
        }

        // CHECK: MfaEnabledAt requires a live secret.
        Assert.Contains("CK_PlatformUsers_Mfa_Secret", (await RefusedAsync(cs, $"UPDATE platform.PlatformUsers SET MfaEnabledAt = SYSDATETIMEOFFSET() WHERE Id = '{user.Id}'")).Message);
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE platform.PlatformUsers SET TotpSecretProtected = 0x01, MfaEnabledAt = SYSDATETIMEOFFSET(), LastTotpTimeStep = 5, RecoveryBatchId = NEWID() WHERE Id = '{user.Id}'", Ct);

        // FK on the challenge table.
        Assert.Contains("FK_PlatformMfaChallenges_PlatformUsers_PlatformUserId", (await RefusedAsync(cs,
            "INSERT INTO platform.PlatformMfaChallenges (Id, PlatformUserId, UserSecurityStamp, CreatedAt, ExpiresAt, FailedAttempts) VALUES (NEWID(), NEWID(), 's', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), 0)")).Message);
        await StockDbChecks.ExecuteAsync(cs, $"INSERT INTO platform.PlatformMfaChallenges (Id, PlatformUserId, UserSecurityStamp, CreatedAt, ExpiresAt, FailedAttempts) VALUES (NEWID(), '{user.Id}', 's', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), 0)", Ct);

        string Code(string hash) => $"INSERT INTO platform.PlatformRecoveryCodes (PlatformUserId, BatchId, CodeHash, CreatedAt) VALUES ('{user.Id}', NEWID(), {hash}, SYSDATETIMEOFFSET())";
        await StockDbChecks.ExecuteAsync(cs, Code(Hash(1)), Ct);
        await StockDbChecks.ExecuteAsync(cs, Code(Hash(2)), Ct);
        Assert.Contains("UX_PlatformRecoveryCodes_User_Hash", (await RefusedAsync(cs, Code(Hash(1)))).Message);

        // Trigger: only UsedAt NULL -> value.
        Assert.Equal(50921, (await RefusedAsync(cs, "UPDATE platform.PlatformRecoveryCodes SET UsedAt = NULL")).Number);
        Assert.Equal(50921, (await RefusedAsync(cs, $"UPDATE platform.PlatformRecoveryCodes SET CodeHash = {Hash(9)}, UsedAt = SYSDATETIMEOFFSET() WHERE CodeHash = {Hash(1)}")).Number);
        Assert.Equal(50921, (await RefusedAsync(cs, $"UPDATE platform.PlatformRecoveryCodes SET BatchId = NEWID() WHERE CodeHash = {Hash(1)}")).Number);
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE platform.PlatformRecoveryCodes SET UsedAt = SYSDATETIMEOFFSET() WHERE CodeHash = {Hash(1)}", Ct);
        Assert.Equal(50921, (await RefusedAsync(cs, $"UPDATE platform.PlatformRecoveryCodes SET UsedAt = NULL WHERE CodeHash = {Hash(1)}")).Number);
        Assert.Equal(50921, (await RefusedAsync(cs, $"UPDATE platform.PlatformRecoveryCodes SET UsedAt = SYSDATETIMEOFFSET() WHERE CodeHash = {Hash(1)}")).Number);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM platform.PlatformRecoveryCodes WHERE UsedAt IS NULL", Ct));
    }

    [Fact]
    public async Task Challenge_consumed_at_cannot_be_reset_to_null_but_normal_consume_works()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var user = NewUser();
        await using (var ctx = db.CreateContext())
        {
            ctx.Add(user);
            await ctx.SaveChangesAsync(Ct);
        }

        await StockDbChecks.ExecuteAsync(cs, $"INSERT INTO platform.PlatformMfaChallenges (Id, PlatformUserId, UserSecurityStamp, CreatedAt, ExpiresAt, FailedAttempts) VALUES (NEWID(), '{user.Id}', 's', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), 0)", Ct);
        await StockDbChecks.ExecuteAsync(cs, "UPDATE platform.PlatformMfaChallenges SET FailedAttempts = 1", Ct); // NULL -> NULL stays allowed
        await StockDbChecks.ExecuteAsync(cs, "UPDATE platform.PlatformMfaChallenges SET ConsumedAt = SYSDATETIMEOFFSET()", Ct); // normal consume
        Assert.Equal(50923, (await RefusedAsync(cs, "UPDATE platform.PlatformMfaChallenges SET ConsumedAt = NULL")).Number);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM platform.PlatformMfaChallenges WHERE ConsumedAt IS NOT NULL", Ct));
    }

    [Fact]
    public async Task Down_is_refused_when_mfa_data_exist_and_otherwise_removes_the_objects()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        await using var ctx = db.CreateContext();
        await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name IN ('PlatformMfaChallenges', 'PlatformRecoveryCodes')", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('platform.PlatformUsers') AND name = 'TotpSecretProtected'", Ct));
        await ctx.Database.MigrateAsync(Ct);

        var user = NewUser();
        ctx.Add(user);
        await ctx.SaveChangesAsync(Ct);
        await StockDbChecks.ExecuteAsync(cs, $"INSERT INTO platform.PlatformMfaChallenges (Id, PlatformUserId, UserSecurityStamp, CreatedAt, ExpiresAt, FailedAttempts) VALUES (NEWID(), '{user.Id}', 's', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), 0)", Ct);
        var ex = await Assert.ThrowsAsync<SqlException>(() => ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct));
        Assert.Equal(50922, ex.Number);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM platform.PlatformMfaChallenges", Ct));

        // An enrolled user alone also blocks Down.
        await StockDbChecks.ExecuteAsync(cs, "DELETE FROM platform.PlatformMfaChallenges", Ct);
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE platform.PlatformUsers SET TotpSecretProtected = 0x01 WHERE Id = '{user.Id}'", Ct);
        Assert.Equal(50922, (await Assert.ThrowsAsync<SqlException>(() => ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct))).Number);
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE platform.PlatformUsers SET TotpSecretProtected = NULL WHERE Id = '{user.Id}'", Ct);
        await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name IN ('PlatformMfaChallenges', 'PlatformRecoveryCodes')", Ct));
    }

    [Fact]
    public async Task Grants_v15_platform_principal_rights_and_runtime_denial()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var user = NewUser();
        await using (var ctx = db.CreateContext())
        {
            ctx.Add(user);
            await ctx.SaveChangesAsync(Ct);
        }

        await StockDbChecks.ExecuteAsync(cs, $"CREATE USER [{RuntimeUser}] WITHOUT LOGIN; CREATE USER [{PlatformUser}] WITHOUT LOGIN", Ct);
        var script = File.ReadAllText(ScriptPath()).Replace("$(RuntimeUser)", RuntimeUser, StringComparison.Ordinal).Replace("$(PlatformUser)", PlatformUser, StringComparison.Ordinal);
        await StockDbChecks.ExecuteAsync(cs, script, Ct);
        await StockDbChecks.ExecuteAsync(cs, script, Ct); // idempotent
        await StockDbChecks.ExecuteAsync(cs, $"INSERT INTO platform.PlatformRecoveryCodes (PlatformUserId, BatchId, CodeHash, CreatedAt) VALUES ('{user.Id}', NEWID(), {Hash(7)}, SYSDATETIMEOFFSET())", Ct);

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(Ct);
        async Task<SqlException?> RunAs(string principal, string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"EXECUTE AS USER = '{principal}'";
            await cmd.ExecuteNonQueryAsync(Ct);
            try
            {
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync(Ct);
                return null;
            }
            catch (SqlException e)
            {
                return e;
            }
            finally
            {
                cmd.CommandText = "REVERT";
                await cmd.ExecuteNonQueryAsync(Ct);
            }
        }

        var challenge = $"INSERT INTO platform.PlatformMfaChallenges (Id, PlatformUserId, UserSecurityStamp, CreatedAt, ExpiresAt, FailedAttempts) VALUES (NEWID(), '{user.Id}', 's', SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), 0);";
        Assert.Null(await RunAs(PlatformUser, challenge + "SELECT COUNT(*) FROM platform.PlatformMfaChallenges; UPDATE platform.PlatformMfaChallenges SET FailedAttempts = 1, ConsumedAt = SYSDATETIMEOFFSET();"));
        Assert.Equal(229, (await RunAs(PlatformUser, "DELETE FROM platform.PlatformMfaChallenges;"))!.Number);
        Assert.Null(await RunAs(PlatformUser, $"UPDATE platform.PlatformUsers SET TotpSecretProtected = 0x01, MfaEnabledAt = SYSDATETIMEOFFSET(), LastTotpTimeStep = 3 WHERE Id = '{user.Id}';"));
        Assert.Null(await RunAs(PlatformUser, $"INSERT INTO platform.PlatformRecoveryCodes (PlatformUserId, BatchId, CodeHash, CreatedAt) VALUES ('{user.Id}', NEWID(), {Hash(8)}, SYSDATETIMEOFFSET()); SELECT COUNT(*) FROM platform.PlatformRecoveryCodes;"));
        Assert.Null(await RunAs(PlatformUser, $"UPDATE platform.PlatformRecoveryCodes SET UsedAt = SYSDATETIMEOFFSET() WHERE CodeHash = {Hash(7)} AND UsedAt IS NULL;"));
        Assert.Equal(230, (await RunAs(PlatformUser, $"UPDATE platform.PlatformRecoveryCodes SET CodeHash = {Hash(9)} WHERE CodeHash = {Hash(8)};"))!.Number); // column-level UPDATE
        Assert.Equal(229, (await RunAs(PlatformUser, "DELETE FROM platform.PlatformRecoveryCodes;"))!.Number);
        Assert.Equal(50921, (await RunAs(PlatformUser, $"UPDATE platform.PlatformRecoveryCodes SET UsedAt = NULL WHERE CodeHash = {Hash(7)};"))!.Number);
        Assert.Equal(15, await StockDbChecks.ScalarAsync<int>(cs, "SELECT CONVERT(int, value) FROM sys.extended_properties WHERE class = 0 AND name = 'YapiMarket.RuntimeGrantsVersion'", Ct));

        // Company runtime never touches schema platform.
        Assert.Equal(229, (await RunAs(RuntimeUser, "SELECT COUNT(*) FROM platform.PlatformRecoveryCodes;"))!.Number);
        Assert.Equal(229, (await RunAs(RuntimeUser, challenge))!.Number);
    }

    private static string ScriptPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "ops", "db", "001_runtime_grants.sql");
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("ops/db/001_runtime_grants.sql not found above the test output directory.");
    }
}
