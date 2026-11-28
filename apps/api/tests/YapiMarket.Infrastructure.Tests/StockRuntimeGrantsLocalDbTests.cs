using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// ops/db/001_runtime_grants.sql (ADR-042 D-4) on a throwaway LocalDB database. LocalDB cannot prove login separation, so the runtime principal
/// is a <c>CREATE USER ... WITHOUT LOGIN</c> user entered with <c>EXECUTE AS USER</c> on the very connection the DbContext uses.
/// Proves: the grants suffice for the full opening-balance flow (create, replace lines, post, replay, reads, health checks) and that
/// UPDATE, DELETE, TRUNCATE, DROP, ALTER and DISABLE TRIGGER on the ledger are refused. Nothing here touches any non-test database.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class StockRuntimeGrantsLocalDbTests
{
    private const string RuntimeUser = "yapi_runtime_test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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

        throw new FileNotFoundException("ops/db/001_runtime_grants.sql was not found above " + AppContext.BaseDirectory);
    }

    /// <summary>Same substitution sqlcmd -v RuntimeUser=... performs.</summary>
    private static Task ApplyScriptAsync(string connectionString, string user = RuntimeUser) =>
        StockDbChecks.ExecuteAsync(connectionString, ScriptText().Replace("$(RuntimeUser)", user, StringComparison.Ordinal), Ct);

    private static async Task<(LocalDbTestDatabase Db, Guid UserId, int[] Variants)> ArrangeAsync(int variants)
    {
        var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        try
        {
            await using var ctx = db.CreateContext();
            var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
            var ids = await StockTestData.AddVariantsAsync(ctx, variants, ct: Ct);
            await StockDbChecks.ExecuteAsync(db.ConnectionString, $"CREATE USER [{RuntimeUser}] WITHOUT LOGIN", Ct);
            await ApplyScriptAsync(db.ConnectionString);
            return (db, user.Id, ids);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    /// <summary>A connection that runs as the restricted user until disposed (REVERT first).</summary>
    private sealed class RestrictedSession : IAsyncDisposable
    {
        private readonly SqlConnection _connection;

        private RestrictedSession(SqlConnection connection) => _connection = connection;

        public static async Task<RestrictedSession> OpenAsync(string connectionString)
        {
            var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = $"EXECUTE AS USER = '{RuntimeUser}'";
            await command.ExecuteNonQueryAsync(Ct);
            return new RestrictedSession(connection);
        }

        public YapiMarketDbContext CreateContext() =>
            new(new DbContextOptionsBuilder<YapiMarketDbContext>().UseSqlServer(_connection).Options);

        public async Task<SqlException> RefusedAsync(string sql)
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = sql;
            return await Assert.ThrowsAsync<SqlException>(() => command.ExecuteNonQueryAsync(Ct));
        }

        public async ValueTask DisposeAsync()
        {
            await using (var revert = _connection.CreateCommand())
            {
                revert.CommandText = "REVERT";
                await revert.ExecuteNonQueryAsync();
            }

            await _connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task The_script_is_idempotent_and_records_its_version()
    {
        var (db, _, _) = await ArrangeAsync(1);
        await using var _ = db;

        await ApplyScriptAsync(db.ConnectionString);
        await ApplyScriptAsync(db.ConnectionString);

        Assert.Equal(15, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT CAST(value AS int) FROM sys.extended_properties WHERE class = 0 AND name = N'YapiMarket.RuntimeGrantsVersion'", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, $"SELECT IS_ROLEMEMBER(N'YapiMarketRuntime', N'{RuntimeUser}')", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.database_principals WHERE name = N'YapiMarketRuntime'", Ct));
    }

    [Fact]
    public async Task The_script_refuses_a_missing_user_a_missing_variable_and_a_db_owner_member()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);

        var noUser = await Assert.ThrowsAsync<SqlException>(() => ApplyScriptAsync(db.ConnectionString, "does_not_exist"));
        Assert.Equal(50002, noUser.Number);
        var noVariable = await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(db.ConnectionString, ScriptText(), Ct));
        Assert.Equal(50001, noVariable.Number);

        await StockDbChecks.ExecuteAsync(db.ConnectionString, $"CREATE USER [{RuntimeUser}] WITHOUT LOGIN; ALTER ROLE db_owner ADD MEMBER [{RuntimeUser}];", Ct);
        var owner = await Assert.ThrowsAsync<SqlException>(() => ApplyScriptAsync(db.ConnectionString));
        Assert.Equal(50003, owner.Number);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.database_principals WHERE name = N'YapiMarketRuntime'", Ct)); // nothing was changed
    }

    [Fact]
    public async Task A_full_opening_balance_flow_works_under_the_grants_and_the_startup_check_is_clean()
    {
        var (db, adminUserId, variants) = await ArrangeAsync(3);
        await using var _ = db;
        await using var session = await RestrictedSession.OpenAsync(db.ConnectionString);
        await using var ctx = session.CreateContext();
        var s = new StockTestServices(ctx);

        // Draft, line replacement (DELETE on OpeningBalanceLines), post, replay, reads.
        var (doc, etag) = await StockTestData.CreateDraftAsync(s, adminUserId, [(variants[0], StockLocationCode.Warehouse, 3m)], Ct);
        var replaced = await s.Runner.ExecuteAsync(async ct =>
        {
            var versioned = (await s.Repository.GetForUpdateAsync(doc.Id, ct))!;
            var rules = await s.Rules.GetAllowsFractionalAsync(variants, ct);
            Assert.True(versioned.Document.ReplaceLines(
                [new OpeningLineInput(variants[1], StockLocationCode.ShelfArea, Quantity.From(8m)), new OpeningLineInput(variants[2], StockLocationCode.Warehouse, Quantity.From(2m))],
                rules).IsSuccess);
            return TransactionOutcome<EntityTag>.CommitWith(await s.Repository.SaveAsync(versioned.Document, ct));
        }, Ct);
        Assert.NotEqual(etag.ToHeaderValue(), replaced.ToHeaderValue());

        Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(s, adminUserId, doc.Id, "grants-1", replaced, ct: Ct));
        Assert.IsType<PostFlowResult.Replayed>(await StockTestData.PostOpeningAsync(s, adminUserId, doc.Id, "grants-1", replaced, ct: Ct));

        // New variants take the sequence (UPDATE on VariantIdSequence) and get their zero rows (INSERT on StockBalances).
        var added = await StockTestData.AddVariantsAsync(ctx, 1, ct: Ct);
        Assert.Single(added);

        // Health checks under the restricted login.
        Assert.Empty(await StockIntegrityChecks.ReconcileAsync(ctx, Ct));
        Assert.Equal(0, await StockIntegrityChecks.CountVariantsMissingBalanceRowsAsync(ctx, Ct));
        Assert.Empty(await StartupIntegrityCheck.RunAsync(ctx, Ct));
        var probe = await StartupIntegrityCheck.ProbeAsync(ctx, Ct);
        Assert.True(probe.TriggerEnabled);
        Assert.False(probe.IsDbOwner || probe.IsSysAdmin || probe.CanUpdate || probe.CanDelete || probe.CanAlter);
        await StartupIntegrityCheck.EnforceAsync(ctx, isDevelopment: false, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct); // would throw on any finding

        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements", Ct)); // the two replaced lines
    }

    [Theory]
    [InlineData("UPDATE dbo.StockMovements SET Quantity = 99")]
    [InlineData("DELETE FROM dbo.StockMovements")]
    [InlineData("TRUNCATE TABLE dbo.StockMovements")]
    [InlineData("DROP TABLE dbo.StockMovements")]
    [InlineData("ALTER TABLE dbo.StockMovements DROP COLUMN Quantity")]
    [InlineData("DISABLE TRIGGER dbo.TR_StockMovements_AppendOnly ON dbo.StockMovements")]
    [InlineData("DROP TRIGGER dbo.TR_StockMovements_AppendOnly")]
    [InlineData("DELETE FROM dbo.StockBalances")]
    [InlineData("TRUNCATE TABLE dbo.StockBalances")]
    [InlineData("DROP TABLE dbo.StockBalances")]
    [InlineData("CREATE TABLE dbo.Evil (Id int)")]
    [InlineData("ALTER ROLE db_owner ADD MEMBER yapi_runtime_test")]
    public async Task The_ledger_cannot_be_updated_deleted_truncated_dropped_or_disarmed_by_the_runtime_user(string statement)
    {
        var (db, adminUserId, variants) = await ArrangeAsync(1);
        await using var _ = db;
        await using (var admin = db.CreateContext())
        {
            var s = new StockTestServices(admin);
            var (doc, etag) = await StockTestData.CreateDraftAsync(s, adminUserId, [(variants[0], StockLocationCode.Warehouse, 3m)], Ct);
            Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(s, adminUserId, doc.Id, "seed-movement", etag, ct: Ct));
        }

        await using (var session = await RestrictedSession.OpenAsync(db.ConnectionString))
        {
            var ex = await session.RefusedAsync(statement);
            Assert.True(ex.Number is 229 or 262 or 1088 or 3701 or 4902 or 15151 or 15247 or 2760, $"unexpected SQL error {ex.Number}: {ex.Message}");
        }

        // Nothing changed.
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements", Ct));
        Assert.Equal(3m, await StockDbChecks.ScalarAsync<decimal>(db.ConnectionString, "SELECT Quantity FROM dbo.StockMovements", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_StockMovements_AppendOnly' AND is_disabled = 0", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.tables WHERE name = N'Evil'", Ct));
        Assert.Empty(await StockDbChecks.ReconcileAsync(db.ConnectionString, Ct));
    }

    [Fact]
    public async Task The_runtime_user_can_write_requests_and_append_events_but_not_change_or_delete_events_or_requests_v7()
    {
        var (db, _, variants) = await ArrangeAsync(1);
        await using var _ = db;
        await using var session = await RestrictedSession.OpenAsync(db.ConnectionString);
        await using var ctx = session.CreateContext();
        var request = new ReplenishmentRequest
        {
            VariantId = variants[0], Status = ReplenishmentStatus.Created, IsOpen = true, InitialQuantity = Quantity.From(5m), Quantity = Quantity.From(5m),
            TriggerType = ReplenishmentTriggerType.Sale, TriggerReferenceId = 1, ShelfQuantityAtTrigger = Quantity.From(1m), ShelfMinimumAtTrigger = Quantity.From(2m), CreatedAt = DateTimeOffset.UtcNow,
        };
        ctx.ReplenishmentRequests.Add(request);
        await ctx.SaveChangesAsync(Ct);
        ctx.ReplenishmentEvents.Add(new ReplenishmentEvent { ReplenishmentRequestId = request.Id, Type = ReplenishmentEventType.Created, NewQuantity = Quantity.From(5m), OccurredAt = DateTimeOffset.UtcNow });
        request.Quantity = Quantity.From(6m);
        await ctx.SaveChangesAsync(Ct);

        Assert.Equal(229, (await session.RefusedAsync("UPDATE dbo.ReplenishmentEvents SET NewQuantity = 9")).Number);
        Assert.Equal(229, (await session.RefusedAsync("DELETE FROM dbo.ReplenishmentEvents")).Number);
        Assert.Equal(229, (await session.RefusedAsync("DELETE FROM dbo.ReplenishmentRequests")).Number);
        Assert.True((await session.RefusedAsync("TRUNCATE TABLE dbo.ReplenishmentEvents")).Number is 229 or 1088 or 4902);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.ReplenishmentEvents", Ct));
    }

    [Fact]
    public async Task The_runtime_user_moves_shipments_forward_through_granted_columns_only_and_cannot_delete_or_truncate_them_v9()
    {
        var (db, user, variants) = await ArrangeAsync(1);
        await using var _ = db;
        // A v8 database carries the table-level DENY UPDATE: applying v9 over it must revoke it (a DENY would beat the column GRANT).
        await StockDbChecks.ExecuteAsync(db.ConnectionString, "DENY UPDATE ON OBJECT::[dbo].[ReplenishmentShipments] TO [YapiMarketRuntime]", Ct);
        await ApplyScriptAsync(db.ConnectionString);
        await using var session = await RestrictedSession.OpenAsync(db.ConnectionString);
        await using var ctx = session.CreateContext();
        var request = new ReplenishmentRequest
        {
            VariantId = variants[0], Status = ReplenishmentStatus.Created, IsOpen = true, InitialQuantity = Quantity.From(5m), Quantity = Quantity.From(5m),
            TriggerType = ReplenishmentTriggerType.Sale, TriggerReferenceId = 1, ShelfQuantityAtTrigger = Quantity.From(1m), ShelfMinimumAtTrigger = Quantity.From(2m), CreatedAt = DateTimeOffset.UtcNow,
        };
        ctx.ReplenishmentRequests.Add(request);
        await ctx.SaveChangesAsync(Ct);
        ctx.ReplenishmentShipments.Add(new ReplenishmentShipment { ReplenishmentRequestId = request.Id, VariantId = variants[0], Quantity = Quantity.From(2m), ShippedAt = DateTimeOffset.UtcNow, ShippedByUserId = user });
        await ctx.SaveChangesAsync(Ct);

        // Identity, quantity and shipping columns: column permission denied (230); DELETE and TRUNCATE stay denied.
        foreach (var column in new[] { "Quantity = 9", "VariantId = 1", "ReplenishmentRequestId = 1", "ShippedAt = SYSDATETIMEOFFSET()", $"ShippedByUserId = '{Guid.NewGuid()}'" })
        {
            Assert.Equal(230, (await session.RefusedAsync($"UPDATE dbo.ReplenishmentShipments SET {column}")).Number);
        }

        Assert.Equal(229, (await session.RefusedAsync("DELETE FROM dbo.ReplenishmentShipments")).Number);
        Assert.True((await session.RefusedAsync("TRUNCATE TABLE dbo.ReplenishmentShipments")).Number is 229 or 1088 or 4902);

        // The receipt columns are granted (the second layer, the trigger, judges the transition).
        var receive = $"UPDATE dbo.ReplenishmentShipments SET Status = 'RECEIVED', ReceivedQuantity = 2, DiscrepancyQuantity = 0, ReceivedAt = DATEADD(SECOND, 5, SYSDATETIMEOFFSET()) AT TIME ZONE 'UTC', ReceivedByUserId = '{user}'";
        Assert.Equal(1, await ctx.Database.ExecuteSqlRawAsync(receive, Ct));
        Assert.Equal(50908, (await session.RefusedAsync("UPDATE dbo.ReplenishmentShipments SET Status = 'RECEIVED'")).Number); // RECEIVED is final
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.ReplenishmentShipments WHERE Status = 'RECEIVED'", Ct));
    }

    [Fact]
    public async Task The_runtime_user_writes_suppliers_and_replaces_variant_supplier_lists_but_cannot_delete_suppliers_v10()
    {
        var (db, _, variants) = await ArrangeAsync(1);
        await using var _ = db;
        await using var session = await RestrictedSession.OpenAsync(db.ConnectionString);
        await using var ctx = session.CreateContext();
        var supplier = new YapiMarket.Domain.Catalog.Supplier("G-1", "Grants", null, null, null, null);
        ctx.Set<YapiMarket.Domain.Catalog.Supplier>().Add(supplier);
        await ctx.SaveChangesAsync(Ct);
        supplier.Deactivate();
        ctx.Set<YapiMarket.Domain.Catalog.VariantSupplier>().Add(new YapiMarket.Domain.Catalog.VariantSupplier(variants[0], supplier.Id, true));
        await ctx.SaveChangesAsync(Ct);
        Assert.Equal(1, await ctx.Set<YapiMarket.Domain.Catalog.VariantSupplier>().Where(m => m.VariantId == variants[0]).ExecuteDeleteAsync(Ct)); // replace = delete + insert

        Assert.Equal(229, (await session.RefusedAsync("DELETE FROM dbo.Suppliers")).Number);
        Assert.True((await session.RefusedAsync("TRUNCATE TABLE dbo.VariantSuppliers")).Number is 229 or 1088 or 4902);
        Assert.Equal(229, (await session.RefusedAsync("UPDATE dbo.VariantSuppliers SET IsDefault = 0")).Number); // rows are replaced, never edited
    }

    [Fact]
    public async Task The_runtime_user_cannot_rewrite_a_movement_through_EF_either_and_balances_cannot_be_deleted()
    {
        var (db, adminUserId, variants) = await ArrangeAsync(1);
        await using var _ = db;
        await using (var admin = db.CreateContext())
        {
            var s = new StockTestServices(admin);
            var (doc, etag) = await StockTestData.CreateDraftAsync(s, adminUserId, [(variants[0], StockLocationCode.Warehouse, 3m)], Ct);
            await StockTestData.PostOpeningAsync(s, adminUserId, doc.Id, "seed-movement-2", etag, ct: Ct);
        }

        await using var session = await RestrictedSession.OpenAsync(db.ConnectionString);
        await using var ctx = session.CreateContext();
        var movement = await ctx.StockMovements.SingleAsync(Ct);
        ctx.StockMovements.Remove(movement);
        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct)); // the guard first; the grants are the layer below it
        Assert.Equal(229, (await session.RefusedAsync("DELETE FROM dbo.StockBalances WHERE VariantId = -1")).Number);
    }
}
