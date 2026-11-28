using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Infrastructure.Audit;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>ADR-055 S1 (migration AddAuditEvents, grants v12): mapping, append-only layers (trigger, interceptor, grants), JSON check, migration on an existing database.</summary>
[Trait("Category", "LocalDb")]
public sealed class AuditEventSchemaLocalDbTests
{
    private const string RuntimeUser = "yapi_audit_test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<SqlException> RefusedAsync(string cs, string sql) =>
        await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(cs, sql, Ct));

    [Fact]
    public async Task Insert_round_trips_with_a_server_utc_time_and_the_json_default()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        var before = DateTimeOffset.UtcNow.AddMinutes(-1);
        var first = new AuditEvent(user.Id, "PRICE_CHANGED", "VARIANT", "1001", "[{\"field\":\"price\",\"old\":\"1\",\"new\":\"2\"}]", "trace-1");
        var system = new AuditEvent(null, "USER_CREATED", "USER", "x");
        ctx.AddRange(first, system);
        await ctx.SaveChangesAsync(Ct);

        await using var read = db.CreateContext();
        var rows = await read.AuditEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync(Ct);
        Assert.Equal(2, rows.Count);
        Assert.True(rows[1].Id > rows[0].Id);
        Assert.Equal(TimeSpan.Zero, rows[0].OccurredAt.Offset);
        Assert.InRange(rows[0].OccurredAt, before, DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal((user.Id, "PRICE_CHANGED", "VARIANT", "1001", "trace-1"), (rows[0].ActorUserId!.Value, rows[0].EventType, rows[0].EntityType, rows[0].EntityId, rows[0].TraceId));
        Assert.Equal(("[]", null, null), (rows[1].Changes, rows[1].ActorUserId?.ToString(), rows[1].TraceId));
    }

    [Fact]
    public async Task Invalid_json_unknown_actor_and_oversized_columns_are_rejected()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        const string cols = "INSERT INTO dbo.AuditEvents (EventType, EntityType, EntityId, Changes) VALUES ('E', 'T', '1', ";
        await StockDbChecks.ExecuteAsync(cs, cols + "N'[]')", Ct);
        Assert.Contains("CK_AuditEvents_Changes_Json", (await RefusedAsync(cs, cols + "N'not json')")).Message);
        Assert.Contains("FK_AuditEvents_Users_ActorUserId", (await RefusedAsync(cs, $"INSERT INTO dbo.AuditEvents (ActorUserId, EventType, EntityType, EntityId) VALUES ('{Guid.NewGuid()}', 'E', 'T', '1')")).Message);
        Assert.Equal(2628, (await RefusedAsync(cs, $"INSERT INTO dbo.AuditEvents (EventType, EntityType, EntityId) VALUES ('{new string('x', 65)}', 'T', '1')")).Number);
    }

    [Fact]
    public async Task Raw_update_and_delete_are_rejected_by_the_trigger_and_the_actor_fk_blocks_user_deletion()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        await using (var ctx = db.CreateContext())
        {
            var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
            ctx.Add(new AuditEvent(user.Id, "E", "T", "1"));
            await ctx.SaveChangesAsync(Ct);
        }

        foreach (var sql in new[] { "UPDATE dbo.AuditEvents SET EntityId = '2'", "DELETE FROM dbo.AuditEvents" })
        {
            var ex = await RefusedAsync(cs, sql);
            Assert.Equal(50914, ex.Number);
            Assert.Contains("append-only", ex.Message);
        }

        Assert.Equal(547, (await RefusedAsync(cs, "DELETE FROM dbo.Users")).Number); // no cascade (an FK from another table may fire first; either way 547)
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.AuditEvents", Ct));
    }

    [Fact]
    public async Task The_interceptor_rejects_modified_and_deleted_entries_but_allows_added()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        ctx.Add(new AuditEvent(null, "E", "T", "1"));
        await ctx.SaveChangesAsync(Ct);

        var row = await ctx.AuditEvents.SingleAsync(Ct);
        ctx.Entry(row).Property(r => r.EntityId).CurrentValue = "2";
        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        ctx.ChangeTracker.Clear();

        row = await ctx.AuditEvents.SingleAsync(Ct);
        ctx.AuditEvents.Remove(row);
        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.AuditEvents", Ct));
    }

    [Fact]
    public async Task Grants_v12_allow_select_and_insert_and_refuse_update_delete_and_truncate()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        await StockDbChecks.ExecuteAsync(cs, $"CREATE USER [{RuntimeUser}] WITHOUT LOGIN", Ct);
        var script = ScriptText().Replace("$(RuntimeUser)", RuntimeUser, StringComparison.Ordinal);
        await StockDbChecks.ExecuteAsync(cs, script, Ct);
        await StockDbChecks.ExecuteAsync(cs, script, Ct); // idempotent

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(Ct);
        async Task<SqlException?> RunAs(string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"EXECUTE AS USER = '{RuntimeUser}'";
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

        Assert.Null(await RunAs("INSERT INTO dbo.AuditEvents (EventType, EntityType, EntityId) VALUES ('E', 'T', '1'); SELECT COUNT(*) FROM dbo.AuditEvents;"));
        Assert.Equal(229, (await RunAs("UPDATE dbo.AuditEvents SET EntityId = '2';"))!.Number);
        Assert.Equal(229, (await RunAs("DELETE FROM dbo.AuditEvents;"))!.Number);
        Assert.True((await RunAs("TRUNCATE TABLE dbo.AuditEvents;"))!.Number is 229 or 1088 or 4902);
    }

    [Fact]
    public async Task Migration_applies_on_an_existing_database_keeps_its_data_and_down_is_refused_once_rows_exist()
    {
        const string previous = "20261117174041_AddPurchaseOrderShipment";
        await using var db = await LocalDbTestDatabase.CreateAtMigrationAsync(previous, Ct);
        var cs = db.ConnectionString;
        // Raw insert: the EF model already has columns this older schema lacks.
        await StockDbChecks.ExecuteAsync(cs, "INSERT INTO dbo.Users (Id, UserName, NormalizedUserName, DisplayName, IsActive, CreatedAt, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES (NEWID(), 'a', 'A', 'A', 1, SYSUTCDATETIME(), 0, 0, 0, 1, 0)", Ct);

        await using var ctx = db.CreateContext();
        await ctx.Database.MigrateAsync(Ct);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.Users", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.AuditEvents", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.triggers WHERE name = 'TR_AuditEvents_AppendOnly' AND is_disabled = 0", Ct));
        Assert.Equal(3, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.AuditEvents') AND name LIKE 'IX[_]AuditEvents%'", Ct));

        ctx.Add(new AuditEvent(null, "E", "T", "1"));
        await ctx.SaveChangesAsync(Ct);
        var down = await Assert.ThrowsAsync<SqlException>(() => ctx.GetService<IMigrator>().MigrateAsync(previous, Ct));
        Assert.Equal(50915, down.Number);
    }

    private static string ScriptText()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "ops", "db", "001_runtime_grants.sql");
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
        }

        throw new FileNotFoundException("ops/db/001_runtime_grants.sql not found");
    }
}
