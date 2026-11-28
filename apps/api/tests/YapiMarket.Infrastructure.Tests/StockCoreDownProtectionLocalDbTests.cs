using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using YapiMarket.Domain.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// M2: the AddStockCore Down guard (error 50902). Down must work on an empty/just-migrated/seeded database and must refuse - changing
/// NOTHING - as soon as stock data exists. All databases are throwaway LocalDB databases (ADR-016).
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class StockCoreDownProtectionLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string AddStockCoreId = "20261101142450_AddStockCore";
    private const string PreviousMigrationId = "20261031011952_EnableReadCommittedSnapshot";

    private static readonly string[] StockTables =
        ["IdempotencyRecords", "OpeningBalanceLines", "OpeningBalances", "StockBalances", "StockLocations", "StockMovements"];

    public static TheoryData<string> DataScenarios =>
    [
        "posted opening (movement + document + idempotency + balance)",
        "raw OPENING movement only",
        "OpeningBalance draft document only",
        "IdempotencyRecord only",
        "non-zero OnHand only",
        "non-zero Reserved only",
    ];

    public static TheoryData<string> RemovableScenarios =>
    [
        "OpeningBalance draft document only",
        "IdempotencyRecord only",
        "non-zero OnHand only",
        "non-zero Reserved only",
    ];

    private static async Task Down(LocalDbTestDatabase db)
    {
        await using var ctx = db.CreateContext();
        try
        {
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        }
        catch
        {
            // Migrations after AddStockCore (e.g. AddCatalogRowVersions) roll back first and commit; restore head so a refusal leaves a head database.
            await using var restore = db.CreateContext();
            await restore.GetService<IMigrator>().MigrateAsync(null, Ct);
            throw;
        }
    }

    private static async Task Up(LocalDbTestDatabase db)
    {
        await using var ctx = db.CreateContext();
        await ctx.GetService<IMigrator>().MigrateAsync(null, Ct);
    }

    private static SqlException FindSql(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is SqlException sql)
            {
                return sql;
            }
        }

        throw new Xunit.Sdk.XunitException("No SqlException in chain: " + ex);
    }

    /// <summary>Everything Down could touch, as one comparable string.</summary>
    private static Task<string> Snapshot(LocalDbTestDatabase db)
    {
        var counts = string.Join(" + '|' + ", StockTables.Select(t => $"CAST((SELECT COUNT(*) FROM dbo.[{t}]) AS varchar(20))"));
        return StockDbChecks.ScalarAsync<string>(db.ConnectionString,
            "SELECT " +
            "(SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY name) FROM sys.tables) + '#' + " +
            "CAST((SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_StockMovements_AppendOnly' AND is_disabled = 0) AS varchar(5)) + '#' + " +
            "CAST((SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Units') AND name = N'AllowsFractionalQuantity') AS varchar(5)) + '#' + " +
            "(SELECT STRING_AGG(MigrationId, ',') WITHIN GROUP (ORDER BY MigrationId) FROM dbo.__EFMigrationsHistory) + '#' + " +
            counts + " + '#' + " +
            "CAST((SELECT ISNULL(SUM(OnHand), 0) + ISNULL(SUM(Reserved), 0) FROM dbo.StockBalances) AS varchar(40))", Ct);
    }

    private static Task<int> HistoryRows(LocalDbTestDatabase db) =>
        StockDbChecks.ScalarAsync<int>(db.ConnectionString, $"SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = N'{AddStockCoreId}'", Ct);

    /// <summary>Creates a database (with one user and one variant) that holds exactly the data of <paramref name="scenario"/>.</summary>
    private static async Task<(LocalDbTestDatabase Db, Guid User, int Variant)> Arrange(string scenario)
    {
        var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        try
        {
            await using var ctx = db.CreateContext();
            var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
            var variant = (await StockTestData.AddVariantsAsync(ctx, 1, ct: Ct)).Single();
            var cs = db.ConnectionString;
            switch (scenario)
            {
                case "posted opening (movement + document + idempotency + balance)":
                {
                    var services = new StockTestServices(ctx);
                    var (doc, _) = await StockTestData.CreateDraftAsync(services, user.Id, [(variant, StockLocationCode.Warehouse, 3m)], Ct);
                    Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(services, user.Id, doc.Id, "down-guard-1", ct: Ct));
                    break;
                }
                case "raw OPENING movement only":
                    await StockDbChecks.ExecuteAsync(cs,
                        "INSERT INTO dbo.StockMovements (MovementType, VariantId, FromLocationId, ToLocationId, Quantity, ReversalOfMovementId, CreatedByUserId, OccurredAt, ReferenceId, ReferenceLineId, ReferenceType) " +
                        $"VALUES ('OPENING', {variant}, 4, 2, 5, NULL, '{user.Id}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', 1, 1, 'OPENING_BALANCE')", Ct);
                    break;
                case "OpeningBalance draft document only":
                    await StockTestData.CreateDraftAsync(new StockTestServices(ctx), user.Id, [(variant, StockLocationCode.Warehouse, 3m)], Ct);
                    break;
                case "IdempotencyRecord only":
                    await StockDbChecks.ExecuteAsync(cs,
                        $"INSERT INTO dbo.IdempotencyRecords (UserId, Operation, IdempotencyKey, RequestHash, ResponseStatusCode, ResponseBody, CreatedAt) VALUES ('{user.Id}', 'postOpeningBalance', 'k1', '{new string('a', 64)}', 200, N'{{}}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC')", Ct);
                    break;
                case "non-zero OnHand only":
                    await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.StockBalances SET OnHand = 0.001 WHERE VariantId = {variant} AND LocationId = 2", Ct);
                    break;
                case "non-zero Reserved only":
                    // CK_StockBalances_Reserved_LessOrEqualOnHand forces OnHand >= Reserved, so OnHand moves too; the Reserved branch is still exercised below.
                    await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.StockBalances SET OnHand = 2, Reserved = 2 WHERE VariantId = {variant} AND LocationId = 2", Ct);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
            }

            return (db, user.Id, variant);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static Task Remove(LocalDbTestDatabase db, string scenario, int variant) => StockDbChecks.ExecuteAsync(db.ConnectionString, scenario switch
    {
        "OpeningBalance draft document only" => "DELETE FROM dbo.OpeningBalances", // lines cascade
        "IdempotencyRecord only" => "DELETE FROM dbo.IdempotencyRecords",
        "non-zero OnHand only" or "non-zero Reserved only" => $"UPDATE dbo.StockBalances SET Reserved = 0, OnHand = 0 WHERE VariantId = {variant}",
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
    }, Ct);

    // ---------- (a) Down works when there is no stock data ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Down_succeeds_on_a_just_migrated_or_demo_seeded_database_and_removes_everything_it_created(bool seed)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed, Ct);
        Assert.Equal(1, await HistoryRows(db));

        await Down(db);

        var cs = db.ConnectionString;
        foreach (var table in StockTables)
        {
            Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, $"SELECT COUNT(*) FROM sys.tables WHERE name = N'{table}'", Ct));
        }

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_StockMovements_AppendOnly'", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Units') AND name = N'AllowsFractionalQuantity'", Ct));
        Assert.Equal(0, await HistoryRows(db));
    }

    [Fact]
    public async Task Down_then_Up_round_trip_on_an_empty_database_restores_the_stock_core()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await Down(db);
        await Up(db);

        var cs = db.ConnectionString;
        Assert.Equal(1, await HistoryRows(db));
        Assert.Equal(8, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockLocations", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_StockMovements_AppendOnly' AND is_disabled = 0", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Units') AND name = N'AllowsFractionalQuantity'", Ct));
    }

    // ---------- (b) + (c) Down is refused when stock data exists, and nothing changes ----------

    [Theory]
    [MemberData(nameof(DataScenarios))]
    public async Task Down_is_refused_with_50902_and_changes_nothing_and_the_database_stays_usable(string scenario)
    {
        var (db, user, _) = await Arrange(scenario);
        await using var _db = db;
        var before = await Snapshot(db);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Down(db));
        var sql = FindSql(ex);
        Assert.Equal(50902, sql.Number);
        Assert.Contains("AddStockCore", sql.Message, StringComparison.Ordinal);
        Assert.Contains("ADR-039", sql.Message, StringComparison.Ordinal);

        // Nothing changed: tables, trigger (enabled), column, history row, row counts and balance sums.
        Assert.Equal(before, await Snapshot(db));
        Assert.Equal(1, await HistoryRows(db));
        foreach (var table in StockTables)
        {
            Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, $"SELECT COUNT(*) FROM sys.tables WHERE name = N'{table}'", Ct));
        }

        // Still fully usable: pending-migration view unchanged, reads work and a further opening posts through the ledger.
        await using var ctx = db.CreateContext();
        Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));
        var movementsBefore = await ctx.StockMovements.CountAsync(Ct);
        var newVariant = (await StockTestData.AddVariantsAsync(ctx, 1, ct: Ct)).Single();
        var services = new StockTestServices(ctx);
        var (doc, _) = await StockTestData.CreateDraftAsync(services, user, [(newVariant, StockLocationCode.Warehouse, 2m)], Ct);
        Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(services, user, doc.Id, "down-guard-after-refusal", ct: Ct));
        Assert.Equal(movementsBefore + 1, await ctx.StockMovements.CountAsync(Ct));
    }

    [Theory]
    [MemberData(nameof(RemovableScenarios))]
    public async Task Down_is_data_driven_refused_while_the_data_exists_and_allowed_after_it_is_removed_then_Up_works_again(string scenario)
    {
        var (db, _, variant) = await Arrange(scenario);
        await using var _db = db;

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Down(db));
        Assert.Equal(50902, FindSql(ex).Number);
        Assert.Equal(1, await HistoryRows(db));

        await Remove(db, scenario, variant);
        await Down(db);
        Assert.Equal(0, await HistoryRows(db));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.tables WHERE name = N'StockBalances'", Ct));

        await Up(db);
        Assert.Equal(1, await HistoryRows(db));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.tables WHERE name = N'StockMovements'", Ct));
    }

    // ---------- generated down scripts, run like SSMS / sqlcmd WITHOUT stop-on-error (review H1) ----------

    [Theory]
    [InlineData(false, "posted opening (movement + document + idempotency + balance)")]
    [InlineData(true, "posted opening (movement + document + idempotency + balance)")]
    [InlineData(false, "IdempotencyRecord only")]
    [InlineData(true, "IdempotencyRecord only")]
    public async Task Generated_down_script_run_past_errors_destroys_nothing_when_stock_data_exists(bool idempotent, string scenario)
    {
        var (db, _, _) = await Arrange(scenario);
        await using var _db = db;
        var script = await DownScript(db, idempotent);
        Assert.Contains("50902", script, StringComparison.Ordinal);
        var before = await Snapshot(db);
        var movementsBefore = await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements", Ct);

        var errors = await RunScriptContinuingPastErrors(db, script);

        Assert.Contains(50902, errors);
        // The connection was closed without a COMMIT of its own; whatever the script committed or left open, the stock data must be intact.
        Assert.Equal(before, await Snapshot(db));
        Assert.Equal(movementsBefore, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements", Ct));
        Assert.Empty(await StockDbChecks.ReconcileAsync(db.ConnectionString, Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_StockMovements_AppendOnly' AND is_disabled = 0", Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generated_down_script_run_past_errors_removes_the_stock_core_on_an_empty_database(bool idempotent)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, UnitsFractionalDefaultConstraintCount, Ct)); // exists before
        // Later migrations hold FKs to StockLocations (StockCountLines); their own Down removes them first in real life, this script only reverts AddStockCore.
        await StockDbChecks.ExecuteAsync(db.ConnectionString, "DROP TABLE dbo.StockCountLines; DROP TABLE dbo.StockCounts;", Ct);
        var errors = await RunScriptContinuingPastErrors(db, await DownScript(db, idempotent));
        Assert.Empty(errors);
        Assert.Equal(0, await HistoryRows(db));
        foreach (var table in StockTables)
        {
            Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, $"SELECT COUNT(*) FROM sys.tables WHERE name = N'{table}'", Ct));
        }

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_StockMovements_AppendOnly'", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString,
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Units') AND name = N'AllowsFractionalQuantity'", Ct));
        // The (system-named) default constraint of the dropped column is gone too.
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, UnitsFractionalDefaultConstraintCount, Ct));
    }

    private const string UnitsFractionalDefaultConstraintCount =
        "SELECT COUNT(*) FROM sys.default_constraints AS dc JOIN sys.columns AS c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id " +
        "WHERE dc.parent_object_id = OBJECT_ID(N'dbo.Units') AND c.name = N'AllowsFractionalQuantity'";

    /// <summary>
    /// The real generated down script (review M-A): guard, drops, EF's history DELETE and the COMMIT are ONE batch (the only GO follows the
    /// COMMIT), in the normal and the idempotent script. So a refused guard also skips the history DELETE and the COMMIT: nothing changes,
    /// the history row stays, and the script's transaction stays OPEN (still holding the guard's table locks) until the session ends.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generated_down_script_is_one_batch_and_after_a_refusal_neither_history_delete_nor_commit_runs_and_the_transaction_stays_open(bool idempotent)
    {
        var (db, _, _) = await Arrange("IdempotencyRecord only");
        await using var _db = db;
        var script = await DownScript(db, idempotent);

        var batches = System.Text.RegularExpressions.Regex
            .Split(script, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Where(b => !string.IsNullOrWhiteSpace(b)).ToArray();
        var batch = Assert.Single(batches); // one batch: nothing can run "after the guard batch"
        var begin = batch.IndexOf("BEGIN TRANSACTION", StringComparison.Ordinal);
        var guard = batch.IndexOf("THROW 50902", StringComparison.Ordinal);
        var firstDrop = batch.IndexOf("DROP ", StringComparison.Ordinal);
        var historyDelete = batch.IndexOf("DELETE FROM [__EFMigrationsHistory]", StringComparison.Ordinal);
        var commit = batch.LastIndexOf("COMMIT", StringComparison.Ordinal);
        Assert.True(begin >= 0 && begin < guard && guard < firstDrop && firstDrop < historyDelete && historyDelete < commit,
            $"Unexpected statement order: begin {begin}, guard {guard}, drop {firstDrop}, history delete {historyDelete}, commit {commit}");

        int tranCountAfterRefusal = -1;
        int historyVisibleFromOtherSession = -1;
        var errors = await RunScriptContinuingPastErrors(db, script, async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT @@TRANCOUNT";
            tranCountAfterRefusal = (int)(await cmd.ExecuteScalarAsync(Ct))!;
            // The history table is not locked by the guard, so another session can read it (RCSI) while the refused script's transaction is open.
            historyVisibleFromOtherSession = await HistoryRows(db);
        });

        Assert.Equal([50902], errors);          // nothing else failed and nothing else ran
        Assert.Equal(1, tranCountAfterRefusal); // BEGIN TRANSACTION ran, COMMIT did not
        Assert.Equal(1, historyVisibleFromOtherSession); // the history DELETE did not run (and was not committed)
        Assert.Equal(1, await HistoryRows(db));         // after the session ended: rolled back, unchanged
    }

    /// <summary>
    /// Negative control for the harness: a guard that lives in a SEPARATE batch (GO) from the DROPs - the shape the migration had before -
    /// is defeated by a continue-on-error runner. This is why the real Down must stay one batch (see the structure test).
    /// </summary>
    [Fact]
    public async Task Harness_negative_control_a_guard_in_its_own_batch_does_not_protect_against_a_continue_on_error_runner()
    {
        var (db, _, _) = await Arrange("IdempotencyRecord only");
        await using var _db = db;
        const string badScript =
            "BEGIN TRANSACTION;\nIF EXISTS (SELECT 1 FROM [dbo].[IdempotencyRecords]) THROW 50902, N'guard', 1;\nGO\n" +
            "DROP TABLE [dbo].[IdempotencyRecords];\nCOMMIT;\nGO\n";

        var errors = await RunScriptContinuingPastErrors(db, badScript);

        Assert.Contains(50902, errors);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM sys.tables WHERE name = N'IdempotencyRecords'", Ct));
    }

    private static async Task<string> DownScript(LocalDbTestDatabase db, bool idempotent)
    {
        await using var ctx = db.CreateContext();
        return ctx.GetService<IMigrator>().GenerateScript(AddStockCoreId, PreviousMigrationId,
            idempotent ? MigrationsSqlGenerationOptions.Idempotent : MigrationsSqlGenerationOptions.Default);
    }

    /// <summary>
    /// Models SSMS / sqlcmd without -b: every batch (split on GO lines) is executed even if an earlier one failed, XACT_ABORT stays OFF.
    /// The connection is not pooled, so closing it ends the session and rolls back any transaction the script left open (what SSMS does
    /// when the operator answers "roll back"). Returns the SQL error numbers that occurred.
    /// </summary>
    private static async Task<List<int>> RunScriptContinuingPastErrors(
        LocalDbTestDatabase db, string script, Func<SqlConnection, Task>? inspectBeforeClose = null)
    {
        var errors = new List<int>();
        await using (var conn = new SqlConnection(db.ConnectionString + ";Pooling=false"))
        {
            await conn.OpenAsync(Ct);
            var batches = System.Text.RegularExpressions.Regex
                .Split(script, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                .Where(b => !string.IsNullOrWhiteSpace(b));
            foreach (var batch in batches)
            {
                try
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = batch;
                    await cmd.ExecuteNonQueryAsync(Ct);
                }
                catch (SqlException ex)
                {
                    errors.Add(ex.Number);
                }
            }

            if (inspectBeforeClose is not null)
            {
                await inspectBeforeClose(conn);
            }
        }

        return errors;
    }

    // ---------- structure: guard first, all destructive statements in the same single batch ----------

    [Fact]
    public void Down_is_one_batch_that_starts_with_the_guard_and_contains_every_destructive_statement()
    {
        var migration = new Persistence.Migrations.AddStockCore();
        var op = Assert.IsType<SqlOperation>(Assert.Single(migration.DownOperations)); // no DropTable/DropColumn/other operation outside the guarded batch
        Assert.StartsWith(Persistence.Migrations.AddStockCore.DownGuardSql, op.Sql, StringComparison.Ordinal);

        var guardThrow = op.Sql.IndexOf("THROW 50902", StringComparison.Ordinal);
        Assert.True(guardThrow > 0);
        var firstDrop = System.Text.RegularExpressions.Regex.Match(op.Sql, @"\bDROP\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Index;
        Assert.True(firstDrop > guardThrow, "No DROP statement may precede the guard.");

        foreach (var table in StockTables)
        {
            Assert.Contains($"DROP TABLE [dbo].[{table}]", op.Sql, StringComparison.Ordinal);
        }

        Assert.Contains("DROP TRIGGER [dbo].[TR_StockMovements_AppendOnly]", op.Sql, StringComparison.Ordinal);
        Assert.Contains("DROP COLUMN [AllowsFractionalQuantity]", op.Sql, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?im)^\s*GO\s*$", op.Sql); // one batch
        // All five guarded tables are read with a lock that is held to the end of the transaction (review M-C).
        Assert.Equal(5, System.Text.RegularExpressions.Regex.Matches(op.Sql, @"WITH \(TABLOCKX, HOLDLOCK\)").Count);
        foreach (var guarded in new[] { "StockMovements", "OpeningBalances", "OpeningBalanceLines", "IdempotencyRecords", "StockBalances" })
        {
            Assert.Contains($"FROM [dbo].[{guarded}] WITH (TABLOCKX, HOLDLOCK)", op.Sql, StringComparison.Ordinal);
        }

        // The Up direction stays guard-free.
        Assert.DoesNotContain("50902", string.Concat(migration.UpOperations.OfType<SqlOperation>().Select(o => o.Sql)), StringComparison.Ordinal);
    }


    // ---------- race: the guard's locks outlive the read (review M1, M-B) ----------

    public static TheoryData<string> RaceScenarios =>
    [
        "StockMovements",
        "OpeningBalances (+ OpeningBalanceLines)",
        "IdempotencyRecords",
        "StockBalances",
    ];

    private static (string WriterSql, string VerifySql) RaceStatements(string scenario, Guid user, int variant) => scenario switch
    {
        "StockMovements" => (
            "INSERT INTO dbo.StockMovements (MovementType, VariantId, FromLocationId, ToLocationId, Quantity, ReversalOfMovementId, CreatedByUserId, OccurredAt, ReferenceId, ReferenceLineId, ReferenceType) " +
            $"VALUES ('OPENING', {variant}, 4, 2, 5, NULL, '{user}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', 1, 1, 'OPENING_BALANCE')",
            "SELECT COUNT(*) FROM dbo.StockMovements"),
        "OpeningBalances (+ OpeningBalanceLines)" => (
            $"INSERT INTO dbo.OpeningBalances (Status, CreatedByUserId, CreatedAt, Revision) VALUES ('DRAFT', '{user}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', 1); " +
            $"INSERT INTO dbo.OpeningBalanceLines (VariantId, LocationId, Quantity, OpeningBalanceId) VALUES ({variant}, 2, 3, SCOPE_IDENTITY())",
            "SELECT COUNT(*) FROM dbo.OpeningBalances o JOIN dbo.OpeningBalanceLines l ON l.OpeningBalanceId = o.OpeningBalanceId"),
        "IdempotencyRecords" => (
            $"INSERT INTO dbo.IdempotencyRecords (UserId, Operation, IdempotencyKey, RequestHash, ResponseStatusCode, ResponseBody, CreatedAt) VALUES ('{user}', 'postOpeningBalance', 'race', '{new string('a', 64)}', 200, N'{{}}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC')",
            "SELECT COUNT(*) FROM dbo.IdempotencyRecords"),
        "StockBalances" => (
            $"UPDATE dbo.StockBalances SET OnHand = 2 WHERE VariantId = {variant} AND LocationId = 2",
            "SELECT COUNT(*) FROM dbo.StockBalances WHERE OnHand <> 0"),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null),
    };

    /// <summary>Polls until a request on this database is blocked by <paramref name="blockerSpid"/> on a lock wait, or the deadline passes.</summary>
    private static async Task<bool> WaitUntilBlocked(LocalDbTestDatabase db, int blockerSpid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var blocked = await StockDbChecks.ScalarAsync<int>(db.ConnectionString,
                $"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {blockerSpid} AND wait_type LIKE N'LCK[_]M%' AND database_id = DB_ID()", Ct);
            if (blocked > 0)
            {
                return true;
            }

            await Task.Delay(100, Ct);
        }

        return false;
    }

    [Theory]
    [MemberData(nameof(RaceScenarios))]
    public async Task Guard_waits_for_a_concurrent_uncommitted_writer_and_then_refuses_instead_of_dropping_committed_data(string scenario)
    {
        var (db, user, variant) = await ArrangeEmptyWithUserAndVariant();
        await using var _db = db;
        var (writerSql, verifySql) = RaceStatements(scenario, user, variant);

        await using var writer = new SqlConnection(db.ConnectionString);
        await writer.OpenAsync(Ct);
        var tx = (SqlTransaction)await writer.BeginTransactionAsync(Ct);
        var committed = false;
        Task? down = null;
        try
        {
            await using (var cmd = writer.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT @@SPID";
                var spid = Convert.ToInt32(await cmd.ExecuteScalarAsync(Ct), System.Globalization.CultureInfo.InvariantCulture);
                cmd.CommandText = writerSql;
                await cmd.ExecuteNonQueryAsync(Ct);

                // Under READ_COMMITTED_SNAPSHOT an unlocked guard would see the table as empty and proceed to the DROPs.
                down = Down(db);
                Assert.True(await WaitUntilBlocked(db, spid, TimeSpan.FromSeconds(20)),
                    "Down (guard) was never observed waiting on the writer's lock: it does not lock the table it reads.");
                Assert.False(down.IsCompleted);
            }

            await tx.CommitAsync(Ct);
            committed = true;

            // The outcome depends on the observed wait: the guard re-reads after the commit and sees the data.
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => down.WaitAsync(TimeSpan.FromSeconds(30), Ct));
            Assert.Equal(50902, FindSql(ex).Number);
            Assert.True(await StockDbChecks.ScalarAsync<int>(db.ConnectionString, verifySql, Ct) >= 1);
            Assert.Equal(1, await HistoryRows(db));
        }
        finally
        {
            if (!committed)
            {
                try
                {
                    await tx.RollbackAsync(Ct);
                }
                catch (InvalidOperationException)
                {
                    // already completed
                }
            }

            if (down is not null)
            {
                try
                {
                    await down.WaitAsync(TimeSpan.FromSeconds(30), Ct);
                }
                catch (Exception)
                {
                    // the outcome was asserted above (or the test already failed)
                }
            }

            await tx.DisposeAsync();
        }
    }

    private static async Task<(LocalDbTestDatabase Db, Guid User, int Variant)> ArrangeEmptyWithUserAndVariant()
    {
        var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        try
        {
            await using var ctx = db.CreateContext();
            var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
            var variant = (await StockTestData.AddVariantsAsync(ctx, 1, ct: Ct)).Single();
            return (db, user.Id, variant);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }
}
