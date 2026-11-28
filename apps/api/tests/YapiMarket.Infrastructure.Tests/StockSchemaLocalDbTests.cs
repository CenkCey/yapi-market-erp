using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence.Migrations;
using YapiMarket.Infrastructure.Persistence.Seed;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// Migration, backfill, constraint and trigger checks of the stock core on throwaway LocalDB databases (ADR-016). Raw SQL is used on
/// purpose: it proves the DATABASE rejects what the application layer already prevents.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class StockSchemaLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string AddStockCoreId = "20261101142450_AddStockCore";
    private const string PreviousMigrationId = "20261031011952_EnableReadCommittedSnapshot";

    private static async Task<SqlException> Rejected(string connectionString, string sql, int number, string expectedText)
    {
        var ex = await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(connectionString, sql, Ct));
        Assert.Equal(number, ex.Number);
        Assert.Contains(expectedText.Split('|'), alt => ex.Message.Contains(alt, StringComparison.Ordinal));
        return ex;
    }

    /// <summary>A user, a variant (with its three zero balance rows) and a ready-made valid OPENING INSERT template.</summary>
    private static async Task<(Guid UserId, int VariantId)> Arrange(LocalDbTestDatabase db)
    {
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        var variant = (await StockTestData.AddVariantsAsync(ctx, 1, ct: Ct)).Single();
        return (user.Id, variant);
    }

    private static string InsertMovement(
        Guid user, int variant, string type = "OPENING", int from = 4, int to = 2, string qty = "5", string refType = "OPENING_BALANCE",
        string refId = "1", string line = "1", string at = "SYSDATETIMEOFFSET() AT TIME ZONE 'UTC'") =>
        "INSERT INTO dbo.StockMovements (MovementType, VariantId, FromLocationId, ToLocationId, Quantity, ReversalOfMovementId, CreatedByUserId, OccurredAt, ReferenceId, ReferenceLineId, ReferenceType) " +
        $"VALUES ('{type}', {variant}, {from}, {to}, {qty}, NULL, '{user}', {at}, {refId}, {line}, '{refType}')";

    // ---------- migration and seed data ----------

    [Fact]
    public async Task Migration_is_applied_and_locations_are_seeded_by_wire_code_with_domain_rules()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        Assert.Contains(AddStockCoreId, await ctx.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));

        var rows = await ctx.Locations.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(StockLocations.All.Count, rows.Count);
        foreach (var rule in StockLocations.All)
        {
            var stored = Assert.Single(rows, r => r.WireCode == rule.WireCode);
            Assert.Equal(rule, stored);
        }

        // The stored id is the mapped id, and the wire code in the table agrees with it (numeric enum values are not what is stored).
        foreach (var rule in StockLocations.All)
        {
            var code = await StockDbChecks.ScalarAsync<string>(db.ConnectionString, $"SELECT Code FROM dbo.StockLocations WHERE LocationId = {StockLocationIds.ToId(rule.Code)}", Ct);
            Assert.Equal(rule.WireCode, code);
        }
    }

    [Fact]
    public async Task Units_AllowsFractionalQuantity_is_bit_not_null_default_zero()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var info = await StockDbChecks.ScalarAsync<string>(db.ConnectionString,
            "SELECT CONCAT(t.name, '|', c.is_nullable, '|', ISNULL(dc.definition, '')) FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id " +
            "LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id WHERE c.object_id = OBJECT_ID(N'dbo.Units') AND c.name = N'AllowsFractionalQuantity'", Ct);
        Assert.Equal("bit|0|(CONVERT([bit],(0)))", info);
    }

    [Fact]
    public async Task Migration_backfills_three_zero_balance_rows_for_every_existing_variant_and_keeps_all_data()
    {
        await using var db = await LocalDbTestDatabase.CreateAtMigrationAsync(PreviousMigrationId, Ct);
        var cs = db.ConnectionString;

        // Catalog data as it exists before the stock core (raw SQL: the current EF model no longer matches this schema).
        await StockDbChecks.ExecuteAsync(cs, """
            INSERT INTO dbo.Units (Code, Name) VALUES (N'PCS', N'Adet'), (N'KG', N'Kilogram');
            INSERT INTO dbo.Categories (Name) VALUES (N'Hirdavat');
            INSERT INTO dbo.ProductFamilies (Name, CategoryId, BrandId) SELECT N'Vida', MIN(Id), NULL FROM dbo.Categories;
            INSERT INTO dbo.ProductVariants (ProductFamilyId, UnitId, Sku, SalesPrice, IsActive)
                SELECT f.Id, u.Id, CONCAT(N'SKU-', u.Code, N'-', n.n), 10, CASE WHEN n.n = 3 THEN 0 ELSE 1 END
                FROM dbo.ProductFamilies f CROSS JOIN dbo.Units u CROSS JOIN (VALUES (1), (2), (3)) n(n);
            """, Ct);
        Assert.Equal(6, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ProductVariants", Ct));

        await using (var ctx = db.CreateContext())
        {
            await ctx.Database.MigrateAsync(Ct);
        }

        Assert.Equal(6, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ProductVariants", Ct));
        Assert.Equal(18, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockBalances", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM dbo.ProductVariants v WHERE (SELECT COUNT(DISTINCT LocationId) FROM dbo.StockBalances b WHERE b.VariantId = v.VariantId AND b.LocationId IN (1, 2, 3)) <> 3", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockBalances WHERE OnHand <> 0 OR Reserved <> 0", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockMovements", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.Units WHERE AllowsFractionalQuantity <> 0", Ct));

        // The backfill statement is idempotent (re-running adds nothing).
        await StockDbChecks.ExecuteAsync(cs, AddStockCore.BackfillBalancesSql, Ct);
        Assert.Equal(18, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockBalances", Ct));
    }

    [Fact]
    public async Task Down_removes_only_stock_objects_and_keeps_catalog_data_then_up_again_works()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        var cs = db.ConnectionString;
        Assert.Equal(24, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockBalances", Ct));

        await using var ctx = db.CreateContext();
        var migrator = ctx.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
        await migrator.MigrateAsync(PreviousMigrationId, Ct);

        foreach (var table in new[] { "StockLocations", "StockBalances", "StockMovements", "OpeningBalances", "OpeningBalanceLines", "IdempotencyRecords" })
        {
            Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, $"SELECT COUNT(*) FROM sys.tables WHERE name = N'{table}'", Ct));
        }

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.Units') AND name = N'AllowsFractionalQuantity'", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_StockMovements_AppendOnly'", Ct));
        Assert.Equal(8, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ProductVariants", Ct));
        Assert.Equal(4, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.Units", Ct));

        await migrator.MigrateAsync(null, Ct); // up again
        Assert.Equal(24, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockBalances", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_StockMovements_AppendOnly'", Ct));
    }

    // ---------- demo seeder ----------

    [Fact]
    public async Task Demo_seeder_creates_three_zero_balance_rows_per_variant_and_stays_idempotent()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        Assert.Equal(8, await ctx.ProductVariants.CountAsync(Ct));
        Assert.Equal(24, await ctx.StockBalances.CountAsync(Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockBalances WHERE OnHand <> 0 OR Reserved <> 0", Ct));
        foreach (var location in StockLocationIds.BalanceLocations)
        {
            Assert.Equal(8, await ctx.StockBalances.CountAsync(b => b.Location == location, Ct));
        }

        Assert.False(await DemoCatalogSeeder.SeedAsync(ctx, Ct));
        Assert.Equal(24, await ctx.StockBalances.CountAsync(Ct));

        // Fractions: kilogram and metre allow them; piece and bag do not.
        var fractional = await ctx.Units.AsNoTracking().ToDictionaryAsync(u => u.Code, u => u.AllowsFractionalQuantity, Ct);
        Assert.True(fractional["KG"]);
        Assert.True(fractional["M"]);
        Assert.False(fractional["PCS"]);
        Assert.False(fractional["BAG"]);
    }

    [Fact]
    public async Task EnsureAsync_adds_only_missing_rows()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var first = await ctx.ProductVariants.OrderBy(v => v.Id).Select(v => v.Id).FirstAsync(Ct);
        await StockDbChecks.ExecuteAsync(db.ConnectionString, $"DELETE FROM dbo.StockBalances WHERE VariantId = {first} AND LocationId = 3", Ct);

        Assert.Equal(1, await StockBalanceRows.EnsureAsync(ctx, [first], Ct));
        await ctx.SaveChangesAsync(Ct);
        Assert.Equal(24, await ctx.StockBalances.CountAsync(Ct));
        Assert.Equal(0, await StockBalanceRows.EnsureAsync(ctx, [first], Ct));
    }

    // ---------- StockBalance constraints ----------

    [Theory]
    [InlineData("UPDATE dbo.StockBalances SET OnHand = -1 WHERE VariantId = {v} AND LocationId = 2", "CK_StockBalances_OnHand_NonNegative")]
    [InlineData("UPDATE dbo.StockBalances SET Reserved = -1 WHERE VariantId = {v} AND LocationId = 2", "CK_StockBalances_Reserved_NonNegative")]
    [InlineData("UPDATE dbo.StockBalances SET Reserved = 1 WHERE VariantId = {v} AND LocationId = 2", "CK_StockBalances_Reserved_LessOrEqualOnHand")]
    [InlineData("UPDATE dbo.StockBalances SET OnHand = 5, Reserved = 1 WHERE VariantId = {v} AND LocationId = 1", "CK_StockBalances_Reserved_ZeroWhereNotAllowed")]
    [InlineData("UPDATE dbo.StockBalances SET OnHand = 5, Reserved = 1 WHERE VariantId = {v} AND LocationId = 3", "CK_StockBalances_Reserved_ZeroWhereNotAllowed")]
    [InlineData("INSERT INTO dbo.StockBalances (VariantId, LocationId, OnHand, Reserved) VALUES ({v}, 4, 0, 0)", "CK_StockBalances_Location_HoldsBalance")]
    public async Task Balance_check_constraints_reject_invalid_rows(string sql, string constraint)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (_, variant) = await Arrange(db);
        await Rejected(db.ConnectionString, sql.Replace("{v}", variant.ToString(System.Globalization.CultureInfo.InvariantCulture)), 547, constraint);
    }

    [Fact]
    public async Task Balance_allows_reserved_up_to_on_hand_at_warehouse_and_rejects_duplicate_or_orphan_rows()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (_, variant) = await Arrange(db);
        await StockDbChecks.ExecuteAsync(db.ConnectionString, $"UPDATE dbo.StockBalances SET OnHand = 5, Reserved = 5 WHERE VariantId = {variant} AND LocationId = 2", Ct);
        await Rejected(db.ConnectionString, $"INSERT INTO dbo.StockBalances (VariantId, LocationId, OnHand, Reserved) VALUES ({variant}, 2, 0, 0)", 2627, "PK_StockBalances");
        await Rejected(db.ConnectionString, "INSERT INTO dbo.StockBalances (VariantId, LocationId, OnHand, Reserved) VALUES (999999, 2, 0, 0)", 547, "FK_StockBalances_ProductVariants_VariantId");
        await Rejected(db.ConnectionString, $"DELETE FROM dbo.ProductVariants WHERE VariantId = {variant}", 547, "FK_StockBalances_ProductVariants_VariantId");
    }

    [Fact]
    public async Task Balance_columns_hold_three_decimals_and_entity_round_trips_exactly()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (_, variant) = await Arrange(db);
        await StockDbChecks.ExecuteAsync(db.ConnectionString, $"UPDATE dbo.StockBalances SET OnHand = 12.345, Reserved = 0.005 WHERE VariantId = {variant} AND LocationId = 2", Ct);
        await using var ctx = db.CreateContext();
        var balance = await ctx.StockBalances.AsNoTracking().SingleAsync(b => b.VariantId == variant && b.Location == StockLocationCode.Warehouse, Ct);
        Assert.Equal(12.345m, balance.OnHand.Value);
        Assert.Equal(0.005m, balance.Reserved.Value);
        Assert.Equal(12.340m, balance.Available.Value);
        Assert.Equal(8, balance.RowVersion.Length);
    }

    // ---------- StockMovement constraints, trigger, index ----------

    [Theory]
    [InlineData("qty: '0'", "CK_StockMovements_Quantity_Positive")]
    [InlineData("qty: '-1'", "CK_StockMovements_Quantity_Positive")]
    [InlineData("from: 2, to: 2", "CK_StockMovements_From_To_Differ|CK_StockMovements_Opening_Shape")]
    [InlineData("type: 'ADJUST'", "CK_StockMovements_MovementType")]
    [InlineData("refType: 'RECEIPT'", "CK_StockMovements_ReferenceType")]
    [InlineData("refId: '0'", "CK_StockMovements_ReferenceId_Positive")]
    [InlineData("from: 1", "CK_StockMovements_Opening_Shape")]
    [InlineData("to: 3", "CK_StockMovements_Opening_Shape")]
    [InlineData("to: 4, from: 2", "CK_StockMovements_Opening_Shape")]
    [InlineData("line: 'NULL'", "CK_StockMovements_Opening_Shape")]
    [InlineData("at: \"SYSDATETIMEOFFSET() AT TIME ZONE 'Turkey Standard Time'\"", "CK_StockMovements_OccurredAt_Utc")]
    public async Task Movement_check_constraints_reject_invalid_rows(string overrides, string constraint)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, variant) = await Arrange(db);

        string qty = "5", type = "OPENING", refType = "OPENING_BALANCE", refId = "1", line = "1", at = "SYSDATETIMEOFFSET() AT TIME ZONE 'UTC'";
        int from = 4, to = 2;
        foreach (var part in overrides.Split(", ", StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split(": ", 2);
            var value = kv[1].Trim('\'', '"');
            switch (kv[0])
            {
                case "qty": qty = value; break;
                case "type": type = value; break;
                case "refType": refType = value; break;
                case "refId": refId = value; break;
                case "line": line = value; break;
                case "from": from = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "to": to = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "at": at = kv[1].Trim('"'); break;
            }
        }

        var sql = InsertMovement(user, variant, type, from, to, qty, refType, refId, line, at);
        await Rejected(db.ConnectionString, sql, 547, constraint);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements", Ct));
    }

    [Fact]
    public async Task Valid_opening_movement_is_accepted_and_the_filtered_unique_index_rejects_a_second_opening_of_the_same_variant_and_location()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, variant) = await Arrange(db);
        await StockDbChecks.ExecuteAsync(db.ConnectionString, InsertMovement(user, variant, to: 2), Ct);
        await StockDbChecks.ExecuteAsync(db.ConnectionString, InsertMovement(user, variant, to: 1), Ct); // other location is fine

        var ex = await Rejected(db.ConnectionString, InsertMovement(user, variant, to: 2, refId: "2", line: "9"), 2601, "UX_StockMovements_Opening");
        Assert.Contains($"({variant}, 2)", ex.Message, StringComparison.Ordinal); // the ledger parses the duplicate key from this message
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements", Ct));
    }

    [Fact]
    public async Task Append_only_trigger_rejects_update_and_delete_even_inside_a_transaction_and_leaves_the_row_intact()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, variant) = await Arrange(db);
        await StockDbChecks.ExecuteAsync(db.ConnectionString, InsertMovement(user, variant, to: 2, qty: "7"), Ct);

        await Rejected(db.ConnectionString, "UPDATE dbo.StockMovements SET Quantity = 99", 50901, "append-only");
        await Rejected(db.ConnectionString, "DELETE FROM dbo.StockMovements", 50901, "append-only");
        await Rejected(db.ConnectionString, "UPDATE dbo.StockMovements SET ReversalOfMovementId = NULL WHERE 1 = 0 OR MovementId > 0", 50901, "append-only");
        Assert.Equal(7m, await StockDbChecks.ScalarAsync<decimal>(db.ConnectionString, "SELECT Quantity FROM dbo.StockMovements", Ct));

        // Through EF the SaveChanges guard (ADR-042 D-1) refuses before any SQL; the trigger above is the second line of defence.
        await using var ctx = db.CreateContext();
        var movement = await ctx.StockMovements.SingleAsync(Ct);
        ctx.StockMovements.Remove(movement);
        await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements", Ct));
    }

    [Fact]
    public async Task Movement_foreign_keys_are_enforced_and_a_user_with_movements_cannot_be_deleted()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, variant) = await Arrange(db);
        await Rejected(db.ConnectionString, InsertMovement(Guid.NewGuid(), variant), 547, "FK_StockMovements_Users_CreatedByUserId");
        await Rejected(db.ConnectionString, InsertMovement(user, 999999), 547, "FK_StockMovements_ProductVariants_VariantId");
        await StockDbChecks.ExecuteAsync(db.ConnectionString, InsertMovement(user, variant), Ct);
        await Rejected(db.ConnectionString, $"DELETE FROM dbo.Users WHERE Id = '{user}'", 547, "FK_StockMovements_Users_CreatedByUserId");
    }

    // ---------- opening-balance documents ----------

    [Fact]
    public async Task Opening_document_status_and_audit_columns_are_constrained()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, variant) = await Arrange(db);
        await using var ctx = db.CreateContext();
        var services = new StockTestServices(ctx);
        var (doc, _) = await StockTestData.CreateDraftAsync(services, user, [(variant, StockLocationCode.Warehouse, 3m)], Ct);

        await Rejected(db.ConnectionString, $"UPDATE dbo.OpeningBalances SET Status = 'POSTED' WHERE OpeningBalanceId = {doc.Id}", 547, "CK_OpeningBalances_Status_Audit_Consistent");
        await Rejected(db.ConnectionString, $"UPDATE dbo.OpeningBalances SET Status = 'DONE' WHERE OpeningBalanceId = {doc.Id}", 547, "CK_OpeningBalances_Status");
        await Rejected(db.ConnectionString, $"UPDATE dbo.OpeningBalances SET Revision = 0 WHERE OpeningBalanceId = {doc.Id}", 547, "CK_OpeningBalances_Revision_Positive");
        await Rejected(db.ConnectionString, $"UPDATE dbo.OpeningBalanceLines SET LocationId = 3 WHERE OpeningBalanceId = {doc.Id}", 547, "CK_OpeningBalanceLines_Location");
        await Rejected(db.ConnectionString, $"UPDATE dbo.OpeningBalanceLines SET Quantity = 0 WHERE OpeningBalanceId = {doc.Id}", 547, "CK_OpeningBalanceLines_Quantity_Positive");
        await Rejected(db.ConnectionString,
            $"INSERT INTO dbo.OpeningBalanceLines (OpeningBalanceId, VariantId, LocationId, Quantity) VALUES ({doc.Id}, {variant}, 2, 1)", 2601, "UX_OpeningBalanceLines_Document_Variant_Location");
    }

    [Fact]
    public async Task Replacing_lines_bumps_Revision_and_changes_the_rowversion_and_ETag_and_removes_the_old_lines()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var setup = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(setup, ct: Ct);
        var variants = await StockTestData.AddVariantsAsync(setup, 3, ct: Ct);

        await using var ctx = db.CreateContext();
        var services = new StockTestServices(ctx);
        var (created, etag1) = await StockTestData.CreateDraftAsync(services, user.Id,
            [(variants[0], StockLocationCode.Warehouse, 4m), (variants[1], StockLocationCode.ShelfArea, 2m)], Ct);
        Assert.Equal(1, created.Revision);
        var originalLineIds = created.Lines.Select(l => l.Id).ToArray();
        Assert.All(originalLineIds, id => Assert.True(id > 0));

        // Replace the lines in a locked, transactional unit of work (as the PUT handler will).
        var etag2 = await services.Runner.ExecuteAsync(async ct =>
        {
            var loaded = (await services.Repository.GetForUpdateAsync(created.Id, ct))!;
            Assert.True(loaded.ETag.Matches(etag1));
            var rules = await services.Rules.GetAllowsFractionalAsync([variants[0], variants[2]], ct);
            var result = loaded.Document.ReplaceLines(
                [new OpeningLineInput(variants[0], StockLocationCode.Warehouse, Quantity.From(9m)), new OpeningLineInput(variants[2], StockLocationCode.ShelfArea, Quantity.From(1m))],
                rules);
            Assert.True(result.IsSuccess);
            return TransactionOutcome<EntityTag>.CommitWith(await services.Repository.SaveAsync(loaded.Document, ct));
        }, Ct);

        Assert.NotEqual(etag1.Value, etag2.Value);
        await using var verify = db.CreateContext();
        var reloaded = await verify.OpeningBalances.AsNoTracking().Include(d => d.Lines).SingleAsync(Ct);
        Assert.Equal(2, reloaded.Revision);
        Assert.Equal(2, reloaded.Lines.Count);
        Assert.DoesNotContain(reloaded.Lines, l => originalLineIds.Contains(l.Id)); // new rows, old ones deleted
        Assert.Equal(etag2.Value, EntityTag.FromRowVersion(reloaded.RowVersion).Value);
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.OpeningBalanceLines", Ct));
    }

    // ---------- idempotency table ----------

    [Fact]
    public async Task Idempotency_records_are_unique_per_user_operation_and_case_sensitive_key()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        var hash = new string('a', 64);
        string Insert(string op, string key) =>
            $"INSERT INTO dbo.IdempotencyRecords (UserId, Operation, IdempotencyKey, RequestHash, ResponseStatusCode, ResponseBody, CreatedAt) VALUES ('{user.Id}', '{op}', '{key}', '{hash}', 200, N'{{}}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC')";

        await StockDbChecks.ExecuteAsync(db.ConnectionString, Insert("postOpeningBalance", "Key-1"), Ct);
        await StockDbChecks.ExecuteAsync(db.ConnectionString, Insert("postOpeningBalance", "key-1"), Ct); // case differs: different key
        await StockDbChecks.ExecuteAsync(db.ConnectionString, Insert("otherOperation", "Key-1"), Ct);
        await Rejected(db.ConnectionString, Insert("postOpeningBalance", "Key-1"), 2601, "UX_IdempotencyRecords_User_Operation_Key");
        await Rejected(db.ConnectionString,
            Insert("postOpeningBalance", "x").Replace("200", "99"), 547, "CK_IdempotencyRecords_ResponseStatusCode");
    }
}
