using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.Infrastructure.Support;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>ADR-057 P1 (migration AddSupportSchema, grants v14): mapping, constraints, append-only layers, platform views and grants via EXECUTE AS USER, migration on an existing database.</summary>
[Trait("Category", "LocalDb")]
public sealed class SupportSchemaLocalDbTests
{
    private const string RuntimeUser = "yapi_support_runtime";
    private const string PlatformUser = "yapi_support_platform";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<SqlException> RefusedAsync(string cs, string sql) =>
        await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(cs, sql, Ct));

    private static SupportRequestRow NewRequest(Guid userId) => new()
    {
        Id = Guid.NewGuid(), RequesterUserId = userId, RequesterDisplayName = "Ali Veli", RequesterRoles = "Manager", Category = "ERROR", Priority = "HIGH",
        Title = "Sayfa acilmiyor", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Route = "/stok/:id",
    };

    [Fact]
    public async Task Request_message_and_event_round_trip_and_numbers_are_unique_and_increasing()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        var agent = new PlatformUserRow { Id = Guid.NewGuid(), UserName = "agent", NormalizedUserName = "AGENT", DisplayName = "Agent", PasswordHash = "h", SecurityStamp = "s", CreatedAt = DateTimeOffset.UtcNow };
        var r1 = NewRequest(user.Id);
        var r2 = NewRequest(user.Id);
        ctx.AddRange(agent, r1, r2);
        await ctx.SaveChangesAsync(Ct);
        ctx.AddRange(
            new SupportMessageRow { RequestId = r1.Id, AuthorRealm = "COMPANY", AuthorUserId = user.Id, AuthorDisplayName = "Ali Veli", Body = "merhaba", CreatedAt = DateTimeOffset.UtcNow },
            new SupportMessageRow { RequestId = r1.Id, AuthorRealm = "PLATFORM", AuthorPlatformUserId = agent.Id, AuthorDisplayName = "Agent", Body = "yanit", CreatedAt = DateTimeOffset.UtcNow },
            new SupportEventRow { RequestId = r1.Id, EventType = "CREATED", ToStatus = "OPEN", ActorRealm = "COMPANY", ActorUserId = user.Id, ActorDisplayName = "Ali Veli", OccurredAt = DateTimeOffset.UtcNow });
        await ctx.SaveChangesAsync(Ct);

        await using var read = db.CreateContext();
        var rows = await read.SupportRequests.AsNoTracking().OrderBy(r => r.Number).ToListAsync(Ct);
        Assert.True(rows[0].Number >= 1 && rows[1].Number > rows[0].Number);
        Assert.Equal(("OPEN", 1, "/stok/:id"), (rows[0].Status, rows[0].Version, rows[0].Route));
        Assert.Equal(2, await read.SupportMessages.CountAsync(Ct));
        Assert.Equal(1, await read.SupportEvents.CountAsync(Ct));
    }

    [Fact]
    public async Task Check_constraints_and_foreign_keys_reject_invalid_rows()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        Guid uid;
        Guid rid;
        await using (var ctx = db.CreateContext())
        {
            uid = (await AuthTestData.AddUserAsync(ctx, ct: Ct)).Id;
            var r = NewRequest(uid);
            rid = r.Id;
            ctx.Add(r);
            await ctx.SaveChangesAsync(Ct);
        }

        const string reqCols = "INSERT INTO support.SupportRequests (Id, RequesterUserId, RequesterDisplayName, RequesterRoles, Category, Priority, Title, Status, Version, CreatedAt, UpdatedAt, ClientChannel, Route) VALUES (NEWID(), ";
        string Req(string category = "ERROR", string title = "t", string status = "OPEN", string route = "NULL", int version = 1, string? user = null) =>
            $"{reqCols}'{user ?? uid.ToString()}', 'n', 'Manager', '{category}', 'NORMAL', N'{title}', '{status}', {version}, SYSUTCDATETIME(), SYSUTCDATETIME(), 'web', {route})";
        await StockDbChecks.ExecuteAsync(cs, Req(), Ct);
        Assert.Contains("CK_SupportRequests_Category", (await RefusedAsync(cs, Req(category: "X"))).Message);
        Assert.Contains("CK_SupportRequests_Status", (await RefusedAsync(cs, Req(status: "DONE"))).Message);
        Assert.Contains("CK_SupportRequests_Title_Length", (await RefusedAsync(cs, Req(title: ""))).Message);
        Assert.Contains("CK_SupportRequests_Route_NoQuery", (await RefusedAsync(cs, Req(route: "'/a?x=1'"))).Message);
        Assert.Contains("CK_SupportRequests_Version_Positive", (await RefusedAsync(cs, Req(version: 0))).Message);
        Assert.Contains("FK_SupportRequests_Users_RequesterUserId", (await RefusedAsync(cs, Req(user: Guid.NewGuid().ToString()))).Message);

        const string msg = "INSERT INTO support.SupportMessages (RequestId, AuthorRealm, AuthorUserId, AuthorPlatformUserId, AuthorDisplayName, Body, CreatedAt) VALUES (";
        Assert.Contains("CK_SupportMessages_Realm_Author", (await RefusedAsync(cs, $"{msg}'{rid}', 'PLATFORM', '{uid}', NULL, 'n', 'b', SYSUTCDATETIME())")).Message);
        Assert.Contains("CK_SupportMessages_Body_Length", (await RefusedAsync(cs, $"{msg}'{rid}', 'COMPANY', '{uid}', NULL, 'n', '', SYSUTCDATETIME())")).Message);
        Assert.Contains("FK_SupportMessages_SupportRequests_RequestId", (await RefusedAsync(cs, $"{msg}'{Guid.NewGuid()}', 'COMPANY', '{uid}', NULL, 'n', 'b', SYSUTCDATETIME())")).Message);
        Assert.Contains("CK_SupportEvents_Realm_Actor", (await RefusedAsync(cs, $"INSERT INTO support.SupportEvents (RequestId, EventType, ActorRealm, ActorUserId, ActorDisplayName, OccurredAt) VALUES ('{rid}', 'X', 'PLATFORM', '{uid}', 'n', SYSUTCDATETIME())")).Message);

        // ADR-057 priority event: both priorities set iff PRIORITY_CHANGED, from the priority vocabulary.
        string Ev(string type, string from, string to) =>
            $"INSERT INTO support.SupportEvents (RequestId, EventType, FromPriority, ToPriority, ActorRealm, ActorUserId, ActorDisplayName, OccurredAt) VALUES ('{rid}', '{type}', {from}, {to}, 'COMPANY', '{uid}', 'n', SYSUTCDATETIME())";
        await StockDbChecks.ExecuteAsync(cs, Ev("PRIORITY_CHANGED", "'LOW'", "'HIGH'"), Ct);
        await StockDbChecks.ExecuteAsync(cs, Ev("CREATED", "NULL", "NULL"), Ct);
        Assert.Contains("CK_SupportEvents_Priority_Pair", (await RefusedAsync(cs, Ev("PRIORITY_CHANGED", "NULL", "NULL"))).Message);
        Assert.Contains("CK_SupportEvents_Priority_Pair", (await RefusedAsync(cs, Ev("PRIORITY_CHANGED", "'LOW'", "NULL"))).Message);
        Assert.Contains("CK_SupportEvents_Priority_Pair", (await RefusedAsync(cs, Ev("PRIORITY_CHANGED", "NULL", "'HIGH'"))).Message);
        Assert.Contains("CK_SupportEvents_Priority_Pair", (await RefusedAsync(cs, Ev("CREATED", "NULL", "'HIGH'"))).Message);
        Assert.Contains("CK_SupportEvents_Priority_Pair", (await RefusedAsync(cs, Ev("STATUS_CHANGED", "'LOW'", "'HIGH'"))).Message);
        Assert.Contains("CK_SupportEvents_ToPriority", (await RefusedAsync(cs, Ev("PRIORITY_CHANGED", "'LOW'", "'URGENT'"))).Message);
        Assert.Contains("CK_SupportEvents_FromPriority", (await RefusedAsync(cs, Ev("PRIORITY_CHANGED", "'URGENT'", "'LOW'"))).Message);
    }

    [Fact]
    public async Task Down_of_AddSupportPriorityEvent_is_refused_with_50920_while_a_PRIORITY_CHANGED_event_exists()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct); // throwaway database, never YapiMarket_Dev
        Guid rid;
        await using (var ctx = db.CreateContext())
        {
            var uid = (await AuthTestData.AddUserAsync(ctx, ct: Ct)).Id;
            var r = NewRequest(uid);
            rid = r.Id;
            ctx.Add(r);
            await ctx.SaveChangesAsync(Ct);
            await StockDbChecks.ExecuteAsync(db.ConnectionString,
                $"INSERT INTO support.SupportEvents (RequestId, EventType, FromPriority, ToPriority, ActorRealm, ActorUserId, ActorDisplayName, OccurredAt) VALUES ('{rid}', 'PRIORITY_CHANGED', 'LOW', 'HIGH', 'COMPANY', '{uid}', 'n', SYSUTCDATETIME())", Ct);
        }

        await using var down = db.CreateContext();
        var ex = await Assert.ThrowsAsync<SqlException>(() => down.GetService<IMigrator>().MigrateAsync("20261126220740_AddSupportSchema", Ct));
        Assert.Equal(50920, ex.Number);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM support.SupportEvents WHERE EventType = 'PRIORITY_CHANGED'", Ct));
    }

    [Fact]
    public async Task Messages_and_events_are_append_only_and_the_interceptor_refuses_changes()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        var r = NewRequest(user.Id);
        ctx.Add(r);
        ctx.Add(new SupportMessageRow { RequestId = r.Id, AuthorUserId = user.Id, AuthorDisplayName = "n", Body = "b", CreatedAt = DateTimeOffset.UtcNow });
        ctx.Add(new SupportEventRow { RequestId = r.Id, EventType = "CREATED", ActorUserId = user.Id, ActorDisplayName = "n", OccurredAt = DateTimeOffset.UtcNow });
        await ctx.SaveChangesAsync(Ct);

        foreach (var sql in new[] { "UPDATE support.SupportMessages SET Body = 'x'", "DELETE FROM support.SupportMessages", "UPDATE support.SupportEvents SET EventType = 'x'", "DELETE FROM support.SupportEvents" })
        {
            Assert.Equal(50916, (await RefusedAsync(cs, sql)).Number);
        }

        var msg = await ctx.SupportMessages.SingleAsync(Ct);
        ctx.Entry(msg).Property(m => m.Body).CurrentValue = "y";
        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Request_version_is_an_optimistic_concurrency_token()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var a = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(a, ct: Ct);
        var r = NewRequest(user.Id);
        a.Add(r);
        await a.SaveChangesAsync(Ct);

        await using var b = db.CreateContext();
        var other = await b.SupportRequests.SingleAsync(Ct);
        other.Status = "CLOSED";
        other.Version++;
        await b.SaveChangesAsync(Ct);

        r.Status = "IN_PROGRESS";
        r.Version++;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => a.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Platform_views_omit_company_user_ids()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cols = await StockDbChecks.ScalarAsync<int>(db.ConnectionString,
            "SELECT COUNT(*) FROM sys.columns c JOIN sys.views v ON v.object_id = c.object_id WHERE SCHEMA_NAME(v.schema_id) = 'platform' AND c.name IN ('RequesterUserId', 'AuthorUserId', 'ActorUserId')", Ct);
        Assert.Equal(0, cols);
        Assert.Equal(3, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.views WHERE SCHEMA_NAME(schema_id) = 'platform'", Ct));
    }

    [Fact]
    public async Task Grants_v14_isolate_the_platform_principal_from_dbo_and_the_runtime_from_platform()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        Guid uid;
        Guid rid;
        Guid aid = Guid.NewGuid();
        await using (var ctx = db.CreateContext())
        {
            uid = (await AuthTestData.AddUserAsync(ctx, ct: Ct)).Id;
            var r = NewRequest(uid);
            rid = r.Id;
            ctx.AddRange(r, new PlatformUserRow { Id = aid, UserName = "agent", NormalizedUserName = "AGENT", DisplayName = "Agent", PasswordHash = "h", SecurityStamp = "s", CreatedAt = DateTimeOffset.UtcNow });
            await ctx.SaveChangesAsync(Ct);
        }

        await StockDbChecks.ExecuteAsync(cs, $"CREATE USER [{RuntimeUser}] WITHOUT LOGIN; CREATE USER [{PlatformUser}] WITHOUT LOGIN", Ct);
        var script = ScriptText().Replace("$(RuntimeUser)", RuntimeUser, StringComparison.Ordinal);
        await StockDbChecks.ExecuteAsync(cs, script, Ct); // without PlatformUser: role created, no member
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, $"SELECT IS_ROLEMEMBER('YapiMarketPlatform', '{PlatformUser}')", Ct));
        var withPlatform = script.Replace("$(PlatformUser)", PlatformUser, StringComparison.Ordinal);
        await StockDbChecks.ExecuteAsync(cs, withPlatform, Ct);
        await StockDbChecks.ExecuteAsync(cs, withPlatform, Ct); // idempotent
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, $"SELECT IS_ROLEMEMBER('YapiMarketPlatform', '{PlatformUser}')", Ct));
        Assert.Equal(15, await StockDbChecks.ScalarAsync<int>(cs, "SELECT CONVERT(int, value) FROM sys.extended_properties WHERE class = 0 AND name = 'YapiMarket.RuntimeGrantsVersion'", Ct));

        await using var conn = new SqlConnection(cs);
        await conn.OpenAsync(Ct);
        async Task<SqlException?> RunAs(string user, string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"EXECUTE AS USER = '{user}'";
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

        // Platform principal: dbo is closed, the requester id is unreadable, views and the allowed writes work.
        Assert.Equal(229, (await RunAs(PlatformUser, "SELECT COUNT(*) FROM dbo.Users;"))!.Number);
        Assert.Equal(229, (await RunAs(PlatformUser, "SELECT COUNT(*) FROM dbo.StockMovements;"))!.Number);
        Assert.Equal(230, (await RunAs(PlatformUser, "SELECT RequesterUserId FROM support.SupportRequests;"))!.Number);
        Assert.Equal(230, (await RunAs(PlatformUser, "SELECT * FROM support.SupportRequests;"))!.Number);
        Assert.Equal(230, (await RunAs(PlatformUser, "SELECT AuthorUserId FROM support.SupportMessages;"))!.Number);
        Assert.Null(await RunAs(PlatformUser, "SELECT COUNT(*) FROM platform.SupportRequestsView; SELECT COUNT(*) FROM platform.SupportMessagesView; SELECT COUNT(*) FROM platform.SupportEventsView;"));
        Assert.Null(await RunAs(PlatformUser, $"INSERT INTO support.SupportMessages (RequestId, AuthorRealm, AuthorPlatformUserId, AuthorDisplayName, Body, CreatedAt) VALUES ('{rid}', 'PLATFORM', '{aid}', 'Agent', 'b', SYSUTCDATETIME());"));
        Assert.Null(await RunAs(PlatformUser, $"INSERT INTO support.SupportEvents (RequestId, EventType, ActorRealm, ActorPlatformUserId, ActorDisplayName, OccurredAt) VALUES ('{rid}', 'STATUS', 'PLATFORM', '{aid}', 'Agent', SYSUTCDATETIME());"));
        Assert.Null(await RunAs(PlatformUser, $"UPDATE support.SupportRequests SET Status = 'IN_PROGRESS', Version = Version + 1, UpdatedAt = SYSUTCDATETIME() WHERE Id = '{rid}';"));
        Assert.Equal(230, (await RunAs(PlatformUser, $"UPDATE support.SupportRequests SET Title = 'x' WHERE Id = '{rid}';"))!.Number);
        Assert.Equal(229, (await RunAs(PlatformUser, "DELETE FROM support.SupportRequests;"))!.Number);
        Assert.Equal(229, (await RunAs(PlatformUser, "UPDATE support.SupportMessages SET Body = 'x';"))!.Number);
        Assert.Equal(229, (await RunAs(PlatformUser, "DELETE FROM support.SupportEvents;"))!.Number);
        Assert.Null(await RunAs(PlatformUser, "SELECT COUNT(*) FROM platform.PlatformUsers;"));

        // Company runtime: support yes, platform schema never.
        Assert.Equal(229, (await RunAs(RuntimeUser, "SELECT COUNT(*) FROM platform.SupportRequestsView;"))!.Number);
        Assert.Equal(229, (await RunAs(RuntimeUser, "SELECT COUNT(*) FROM platform.PlatformUsers;"))!.Number);
        Assert.Equal(229, (await RunAs(RuntimeUser, "SELECT COUNT(*) FROM platform.PlatformSessions;"))!.Number);
        Assert.Null(await RunAs(RuntimeUser, "SELECT RequesterUserId FROM support.SupportRequests; SELECT COUNT(*) FROM support.SupportMessages; SELECT COUNT(*) FROM support.SupportEvents;"));
        Assert.Null(await RunAs(RuntimeUser, $"INSERT INTO support.SupportMessages (RequestId, AuthorRealm, AuthorUserId, AuthorDisplayName, Body, CreatedAt) VALUES ('{rid}', 'COMPANY', '{uid}', 'n', 'b', SYSUTCDATETIME());"));
        Assert.Null(await RunAs(RuntimeUser, $"UPDATE support.SupportRequests SET Status = 'CLOSED' WHERE Id = '{rid}';"));
        Assert.Equal(229, (await RunAs(RuntimeUser, "DELETE FROM support.SupportRequests;"))!.Number);
        Assert.Equal(229, (await RunAs(RuntimeUser, "UPDATE support.SupportMessages SET Body = 'x';"))!.Number);
        Assert.Equal(229, (await RunAs(RuntimeUser, "DELETE FROM support.SupportEvents;"))!.Number);

        // Realm forgery (ADR-057): the platform principal cannot write COMPANY rows, the runtime cannot write PLATFORM rows, in either column pairing.
        const string msgCols = "INSERT INTO support.SupportMessages (RequestId, AuthorRealm, AuthorUserId, AuthorPlatformUserId, AuthorDisplayName, Body, CreatedAt) VALUES ";
        const string evtCols = "INSERT INTO support.SupportEvents (RequestId, EventType, ActorRealm, ActorUserId, ActorPlatformUserId, ActorDisplayName, OccurredAt) VALUES ";
        Assert.Equal(50919, (await RunAs(PlatformUser, $"{msgCols}('{rid}', 'COMPANY', '{uid}', NULL, 'forged', 'b', SYSUTCDATETIME());"))!.Number);
        Assert.Equal(50919, (await RunAs(PlatformUser, $"{evtCols}('{rid}', 'X', 'COMPANY', '{uid}', NULL, 'forged', SYSUTCDATETIME());"))!.Number);
        Assert.Equal(547, (await RunAs(PlatformUser, $"{msgCols}('{rid}', 'COMPANY', NULL, '{aid}', 'forged', 'b', SYSUTCDATETIME());"))!.Number); // COMPANY without a company user id
        Assert.Equal(547, (await RunAs(PlatformUser, $"{evtCols}('{rid}', 'X', 'COMPANY', NULL, '{aid}', 'forged', SYSUTCDATETIME());"))!.Number);
        Assert.Equal(547, (await RunAs(PlatformUser, $"{msgCols}('{rid}', 'PLATFORM', '{uid}', '{aid}', 'forged', 'b', SYSUTCDATETIME());"))!.Number); // both ids
        Assert.Equal(50918, (await RunAs(RuntimeUser, $"{msgCols}('{rid}', 'PLATFORM', NULL, '{aid}', 'forged', 'b', SYSUTCDATETIME());"))!.Number);
        Assert.Equal(50918, (await RunAs(RuntimeUser, $"{evtCols}('{rid}', 'X', 'PLATFORM', NULL, '{aid}', 'forged', SYSUTCDATETIME());"))!.Number);
        Assert.Equal(547, (await RunAs(RuntimeUser, $"{msgCols}('{rid}', 'COMPANY', '{uid}', '{aid}', 'forged', 'b', SYSUTCDATETIME());"))!.Number); // company row carrying a platform id
        Assert.Equal(547, (await RunAs(RuntimeUser, $"{evtCols}('{rid}', 'X', 'COMPANY', NULL, NULL, 'forged', SYSUTCDATETIME());"))!.Number);
        Assert.Equal(230, (await RunAs(RuntimeUser, $"UPDATE support.SupportRequests SET Title = 'x' WHERE Id = '{rid}';"))!.Number); // column-level UPDATE
        Assert.Equal(230, (await RunAs(RuntimeUser, $"UPDATE support.SupportRequests SET RequesterUserId = '{aid}' WHERE Id = '{rid}';"))!.Number);
    }

    [Fact]
    public async Task Down_succeeds_on_an_empty_support_schema_and_drops_tables_and_views()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        await ctx.GetService<IMigrator>().MigrateAsync("20261126125131_AddUserManagementColumns", Ct);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.tables WHERE SCHEMA_NAME(schema_id) IN ('support', 'platform')", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.views WHERE SCHEMA_NAME(schema_id) = 'platform'", Ct));
        await ctx.Database.MigrateAsync(Ct); // and up again
        Assert.Equal(7, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.tables WHERE SCHEMA_NAME(schema_id) IN ('support', 'platform')", Ct));
    }

    [Fact]
    public async Task Reapplying_the_script_over_a_database_at_version_13_with_the_denies_in_place_works()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        await StockDbChecks.ExecuteAsync(cs, $"CREATE USER [{RuntimeUser}] WITHOUT LOGIN", Ct);
        var script = ScriptText().Replace("$(RuntimeUser)", RuntimeUser, StringComparison.Ordinal);
        await StockDbChecks.ExecuteAsync(cs, script, Ct);
        // Simulate a database still at v13: version property back, support grants gone; the unconditional DENYs stay and are re-issued.
        await StockDbChecks.ExecuteAsync(cs, "EXEC sys.sp_updateextendedproperty @name = N'YapiMarket.RuntimeGrantsVersion', @value = 13; REVOKE SELECT, INSERT ON OBJECT::[support].[SupportRequests] FROM [YapiMarketRuntime]; REVOKE UPDATE ON OBJECT::[support].[SupportRequests] FROM [YapiMarketRuntime];", Ct);
        await StockDbChecks.ExecuteAsync(cs, script, Ct);
        await StockDbChecks.ExecuteAsync(cs, script, Ct);
        Assert.Equal(15, await StockDbChecks.ScalarAsync<int>(cs, "SELECT CAST(value AS int) FROM sys.extended_properties WHERE class = 0 AND name = N'YapiMarket.RuntimeGrantsVersion'", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.database_permissions p WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID('YapiMarketRuntime') AND p.state = 'D' AND p.class = 1 AND p.major_id = OBJECT_ID('support.SupportMessages') AND p.permission_name = 'UPDATE'", Ct));
    }

    [Fact]
    public async Task Real_sqlcmd_requires_the_PlatformUser_variable_and_accepts_an_empty_or_a_named_value()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        await StockDbChecks.ExecuteAsync(cs, $"CREATE USER [{RuntimeUser}] WITHOUT LOGIN; CREATE USER [{PlatformUser}] WITHOUT LOGIN", Ct);
        var b = new SqlConnectionStringBuilder(cs);
        var path = ScriptPath();

        var lastOutput = "";
        async Task<int?> Run(params string[] vars)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("sqlcmd") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "-S", b.DataSource, "-d", b.InitialCatalog, "-E", "-b", "-i", path }.Concat(vars))
            {
                psi.ArgumentList.Add(a);
            }

            try
            {
                using var p = System.Diagnostics.Process.Start(psi)!;
                lastOutput = await p.StandardOutput.ReadToEndAsync(Ct);
                lastOutput += await p.StandardError.ReadToEndAsync(Ct);
                await p.WaitForExitAsync(Ct);
                return p.ExitCode;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null; // sqlcmd not installed on this machine: nothing to verify
            }
        }

        if (await Run("-v", $"RuntimeUser={RuntimeUser}", "PlatformUser=NONE") is not { } emptyCode)
        {
            return;
        }

        Assert.True(emptyCode == 0, lastOutput);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, $"SELECT IS_ROLEMEMBER('YapiMarketPlatform', '{PlatformUser}')", Ct));
        Assert.Equal(0, await Run("-v", $"RuntimeUser={RuntimeUser}", $"PlatformUser={PlatformUser}"));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, $"SELECT IS_ROLEMEMBER('YapiMarketPlatform', '{PlatformUser}')", Ct));
        Assert.NotEqual(0, await Run("-v", $"RuntimeUser={RuntimeUser}")); // undefined variable stops sqlcmd
        Assert.NotEqual(0, await Run("-v", $"RuntimeUser={RuntimeUser}", $"PlatformUser={RuntimeUser}")); // platform user cannot be the runtime user
    }

    [Fact]
    public async Task Migration_applies_on_an_existing_database_keeps_its_data_and_down_is_refused_once_rows_exist()
    {
        const string previous = "20261126125131_AddUserManagementColumns";
        await using var db = await LocalDbTestDatabase.CreateAtMigrationAsync(previous, Ct);
        var cs = db.ConnectionString;
        await StockDbChecks.ExecuteAsync(cs, "INSERT INTO dbo.Users (Id, UserName, NormalizedUserName, DisplayName, IsActive, CreatedAt, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount) VALUES (NEWID(), 'a', 'A', 'A', 1, SYSUTCDATETIME(), 0, 0, 0, 1, 0)", Ct);

        await using var ctx = db.CreateContext();
        await ctx.Database.MigrateAsync(Ct);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.Users", Ct));
        Assert.Equal(7, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE SCHEMA_NAME(schema_id) IN ('support', 'platform')", Ct));
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.triggers WHERE name IN ('TR_SupportMessages_AppendOnly', 'TR_SupportEvents_AppendOnly') AND is_disabled = 0", Ct));

        var user = await ctx.Users.SingleAsync(Ct);
        ctx.Add(NewRequest(user.Id));
        await ctx.SaveChangesAsync(Ct);
        var down = await Assert.ThrowsAsync<SqlException>(() => ctx.GetService<IMigrator>().MigrateAsync(previous, Ct));
        Assert.Equal(50917, down.Number);
    }

    private static string ScriptText() => File.ReadAllText(ScriptPath());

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

        throw new FileNotFoundException("ops/db/001_runtime_grants.sql not found");
    }
}
