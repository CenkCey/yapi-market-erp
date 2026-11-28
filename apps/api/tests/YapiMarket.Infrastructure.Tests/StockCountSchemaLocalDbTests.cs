using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Domain.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Stock count schema (ADR-048 D3/D9): EF mapping round trip, CHECKs, the open-line filtered unique index, ADJUSTMENT movement rules and the guarded Down (migration AddStockCounts).</summary>
[Trait("Category", "LocalDb")]
public sealed class StockCountSchemaLocalDbTests
{
    private const string PreviousMigrationId = "20261110231618_AddSalesAndSaleMovementRules";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<SqlException> Rejected(string cs, string sql, int number, string expectedText)
    {
        var ex = await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(cs, sql, Ct));
        Assert.Equal(number, ex.Number);
        Assert.Contains(expectedText, ex.Message, StringComparison.Ordinal);
        return ex;
    }

    private static async Task<(Guid UserId, int[] Variants)> ArrangeAsync(LocalDbTestDatabase db, int variants = 2)
    {
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        return (user.Id, await StockTestData.AddVariantsAsync(ctx, variants, ct: Ct));
    }

    private static string InsertCount(Guid user, string status = "SUBMITTED", string close = "NULL, NULL", int revision = 1) =>
        "INSERT INTO dbo.StockCounts (Status, CreatedByUserId, CreatedAt, ClosedByUserId, ClosedAt, Revision) " +
        $"VALUES ('{status}', '{user}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', {close}, {revision})";

    private static string InsertLine(long count, int variant, int location = 1, string system = "5", string counted = "3", string reason = "COUNT", string note = "NULL", int open = 1) =>
        "INSERT INTO dbo.StockCountLines (StockCountId, VariantId, LocationId, SystemQuantity, CountedQuantity, Reason, Note, IsOpen) " +
        $"VALUES ({count}, {variant}, {location}, {system}, {counted}, '{reason}', {note}, {open})";

    private static string InsertMovement(Guid user, int variant, string type, int from, int to, string refType = "STOCK_COUNT", string line = "1", string reversalOf = "NULL") =>
        "INSERT INTO dbo.StockMovements (MovementType, VariantId, FromLocationId, ToLocationId, Quantity, ReversalOfMovementId, CreatedByUserId, OccurredAt, ReferenceId, ReferenceLineId, ReferenceType) " +
        $"VALUES ('{type}', {variant}, {from}, {to}, 2, {reversalOf}, '{user}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', 1, {line}, '{refType}')";

    [Fact]
    public async Task Count_round_trips_through_the_mapping_and_closing_changes_the_rowversion_and_frees_the_open_lines()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, variants) = await ArrangeAsync(db);
        var approver = await NewUserAsync(db, "approver");
        var lines = variants.Select(v => new StockCountLineInput(v, StockLocationCode.ShelfArea, Quantity.From(5m), Quantity.From(3.5m), StockCountReason.Other, " lost ")).ToList();
        var count = StockCount.Create(lines, user, DateTimeOffset.UtcNow).Value;

        await using (var ctx = db.CreateContext())
        {
            ctx.Set<StockCount>().Add(count);
            await ctx.SaveChangesAsync(Ct);
            Assert.True(count.Id >= 1 && count.Lines.All(l => l.Id >= 1) && count.RowVersion.Length == 8);
        }

        byte[] before;
        await using (var ctx = db.CreateContext())
        {
            var loaded = await ctx.Set<StockCount>().Include(c => c.Lines).SingleAsync(Ct);
            before = loaded.RowVersion;
            Assert.Equal(StockCountStatus.Submitted, loaded.Status);
            Assert.All(loaded.Lines, l => { Assert.Equal(3.5m, l.CountedQuantity.Value); Assert.Equal("lost", l.Note); Assert.True(l.IsOpen); });
            Assert.True(loaded.Approve(approver, DateTimeOffset.UtcNow).IsSuccess);
            await ctx.SaveChangesAsync(Ct);
        }

        await using (var ctx = db.CreateContext())
        {
            var loaded = await ctx.Set<StockCount>().AsNoTracking().Include(c => c.Lines).SingleAsync(Ct);
            Assert.Equal(StockCountStatus.Approved, loaded.Status);
            Assert.Equal(2, loaded.Revision);
            Assert.NotEqual(before, loaded.RowVersion);
            Assert.All(loaded.Lines, l => Assert.False(l.IsOpen));
        }
    }

    private static async Task<Guid> NewUserAsync(LocalDbTestDatabase db, string name)
    {
        await using var ctx = db.CreateContext();
        return (await AuthTestData.AddUserAsync(ctx, name, ct: Ct)).Id;
    }

    [Fact]
    public async Task Count_check_constraints_open_line_unique_index_and_foreign_keys_reject_bad_rows()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, variants) = await ArrangeAsync(db);
        var closed = $"'{user}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC'";

        await Rejected(cs, InsertCount(user, "DONE"), 547, "CK_StockCounts_Status");
        await Rejected(cs, InsertCount(user, revision: 0), 547, "CK_StockCounts_Revision_Positive");
        await Rejected(cs, InsertCount(user, "APPROVED"), 547, "CK_StockCounts_Status_Audit_Consistent"); // closed without audit
        await Rejected(cs, InsertCount(user, close: closed), 547, "CK_StockCounts_Status_Audit_Consistent"); // submitted with close data
        await Rejected(cs, InsertCount(user, "REJECTED", $"'{user}', NULL"), 547, "CK_StockCounts_Status_Audit_Consistent"); // closer without time
        await Rejected(cs, InsertCount(Guid.NewGuid()), 547, "FK_StockCounts_Users_CreatedByUserId");
        await StockDbChecks.ExecuteAsync(cs, InsertCount(user, "CANCELLED", closed), Ct);

        await StockDbChecks.ExecuteAsync(cs, InsertCount(user), Ct);
        var countId = await StockDbChecks.ScalarAsync<long>(cs, "SELECT StockCountId FROM dbo.StockCounts WHERE Status = 'SUBMITTED'", Ct);
        var v = variants[0];
        await Rejected(cs, InsertLine(countId, v, location: 3), 547, "CK_StockCountLines_Location"); // not countable
        await Rejected(cs, InsertLine(countId, v, system: "-1"), 547, "CK_StockCountLines_SystemQuantity_Range");
        await Rejected(cs, InsertLine(countId, v, counted: "-1"), 547, "CK_StockCountLines_CountedQuantity_Range");
        await Rejected(cs, InsertLine(countId, v, counted: "1000000000"), 547, "CK_StockCountLines_CountedQuantity_Range");
        await Rejected(cs, InsertLine(countId, v, reason: "WHIM"), 547, "CK_StockCountLines_Reason");
        await Rejected(cs, InsertLine(countId, v, reason: "OTHER"), 547, "CK_StockCountLines_Note_Required_For_Other");
        await Rejected(cs, InsertLine(countId, v, note: "N''"), 547, "CK_StockCountLines_Note_Length");
        await Rejected(cs, InsertLine(countId, 999999), 547, "FK_StockCountLines_ProductVariants_VariantId");
        await Rejected(cs, InsertLine(countId + 100, v), 547, "FK_StockCountLines_StockCounts_StockCountId");

        await StockDbChecks.ExecuteAsync(cs, InsertLine(countId, v, reason: "OTHER", note: "N'x'"), Ct);
        await Rejected(cs, InsertLine(countId, v), 2601, "UX_StockCountLines_Open_Variant_Location"); // second open line, same variant x location
        await StockDbChecks.ExecuteAsync(cs, InsertLine(countId, v, location: 2), Ct); // other location is fine
        await StockDbChecks.ExecuteAsync(cs, InsertLine(countId, v, open: 0), Ct); // closed lines may repeat
        await StockDbChecks.ExecuteAsync(cs, InsertLine(countId, v, open: 0), Ct);
        await StockDbChecks.ExecuteAsync(cs, "UPDATE dbo.StockCountLines SET IsOpen = 0 WHERE LocationId = 1 AND IsOpen = 1", Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertLine(countId, v), Ct); // freed
    }

    [Fact]
    public async Task Adjustment_movements_follow_their_shape()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, variants) = await ArrangeAsync(db, 1);
        var v = variants[0];

        await Rejected(cs, InsertMovement(user, v, "ADJUSTMENT", 1, 2), 547, "CK_StockMovements_Adjustment_Shape"); // no ADJUSTMENT leg
        await Rejected(cs, InsertMovement(user, v, "ADJUSTMENT", 8, 6), 547, "CK_StockMovements_Adjustment_Shape"); // customer is not countable
        await Rejected(cs, InsertMovement(user, v, "ADJUSTMENT", 8, 1, refType: "SALE"), 547, "CK_StockMovements_Adjustment_Shape");
        await Rejected(cs, InsertMovement(user, v, "ADJUSTMENT", 8, 1, line: "NULL"), 547, "CK_StockMovements_Adjustment_Shape");
        await Rejected(cs, InsertMovement(user, v, "OPENING", 8, 1, refType: "STOCK_COUNT"), 547, "CK_StockMovements_Opening_Shape");
        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v, "ADJUSTMENT", 8, 1), Ct); // surplus on shelf
        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v, "ADJUSTMENT", 2, 8, line: "2"), Ct); // shortage in warehouse
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockMovements", Ct));
    }

    [Fact]
    public async Task Down_is_refused_while_counts_exist_and_otherwise_removes_the_objects_and_up_restores_them()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, _) = await ArrangeAsync(db, 1);
        await StockDbChecks.ExecuteAsync(cs, InsertCount(user), Ct);

        await using (var ctx = db.CreateContext())
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct));
            Assert.Equal(50903, ex.Number);
        }

        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockCounts", Ct)); // untouched

        await StockDbChecks.ExecuteAsync(cs, "DELETE FROM dbo.StockCounts", Ct);
        await using (var ctx = db.CreateContext())
        {
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        }

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name IN (N'StockCounts', N'StockCountLines')", Ct));
        await using (var ctx = db.CreateContext())
        {
            await ctx.Database.MigrateAsync(Ct);
        }

        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name IN (N'StockCounts', N'StockCountLines')", Ct));
    }
}
