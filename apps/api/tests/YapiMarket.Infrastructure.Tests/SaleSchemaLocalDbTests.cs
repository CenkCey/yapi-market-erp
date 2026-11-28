using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Domain.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Sales schema (ADR-048 D9): EF mapping round trip, CHECKs, unique indexes, SALE movement rules and the guarded Down (migration AddSalesAndSaleMovementRules).</summary>
[Trait("Category", "LocalDb")]
public sealed class SaleSchemaLocalDbTests
{
    private const string PreviousMigrationId = "20261110154111_AddShelvesAndStockPolicy";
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

    private static string InsertSale(Guid user, string status = "COMPLETED", string cancel = "NULL, NULL, NULL", int revision = 1) =>
        "INSERT INTO dbo.Sales (Status, CreatedByUserId, CreatedAt, CancelledByUserId, CancelledAt, CancelReason, Revision) " +
        $"VALUES ('{status}', '{user}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', {cancel}, {revision})";

    private static string InsertLine(long sale, int variant, string qty = "2", string price = "9.50") =>
        $"INSERT INTO dbo.SaleLines (SaleId, VariantId, Quantity, UnitPrice) VALUES ({sale}, {variant}, {qty}, {price})";

    private static string InsertMovement(Guid user, int variant, string type, int from, int to, string reversalOf = "NULL", string refType = "SALE") =>
        "INSERT INTO dbo.StockMovements (MovementType, VariantId, FromLocationId, ToLocationId, Quantity, ReversalOfMovementId, CreatedByUserId, OccurredAt, ReferenceId, ReferenceLineId, ReferenceType) " +
        $"VALUES ('{type}', {variant}, {from}, {to}, 2, {reversalOf}, '{user}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', 1, 1, '{refType}')";

    [Fact]
    public async Task Sale_round_trips_through_the_mapping_and_cancel_changes_the_rowversion()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, variants) = await ArrangeAsync(db);
        var sale = Sale.Create(variants.Select(v => new SaleLineInput(v, Quantity.From(2.5m), 9.5m)).ToList(), user, DateTimeOffset.UtcNow).Value;

        await using (var ctx = db.CreateContext())
        {
            ctx.Set<Sale>().Add(sale);
            await ctx.SaveChangesAsync(Ct);
            Assert.True(sale.Id >= 1 && sale.Lines.All(l => l.Id >= 1) && sale.RowVersion.Length == 8);
        }

        byte[] before;
        await using (var ctx = db.CreateContext())
        {
            var loaded = await ctx.Set<Sale>().Include(s => s.Lines).SingleAsync(Ct);
            before = loaded.RowVersion;
            Assert.Equal(SaleStatus.Completed, loaded.Status);
            Assert.Equal(variants.Length, loaded.Lines.Count);
            Assert.All(loaded.Lines, l => { Assert.Equal(2.5m, l.Quantity.Value); Assert.Equal(9.5m, l.UnitPrice); });
            var ids = loaded.Lines.ToDictionary(l => l.Id, l => l.Id + 1000);
            Assert.True(loaded.Cancel(user, "wrong item", DateTimeOffset.UtcNow, ids).IsSuccess);
            await ctx.SaveChangesAsync(Ct);
        }

        await using (var ctx = db.CreateContext())
        {
            var loaded = await ctx.Set<Sale>().AsNoTracking().SingleAsync(Ct);
            Assert.Equal(SaleStatus.Cancelled, loaded.Status);
            Assert.Equal(2, loaded.Revision);
            Assert.Equal("wrong item", loaded.CancelReason);
            Assert.NotEqual(before, loaded.RowVersion);
        }
    }

    [Fact]
    public async Task Sale_check_constraints_unique_line_and_foreign_keys_reject_bad_rows()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, variants) = await ArrangeAsync(db);

        await Rejected(cs, InsertSale(user, "DONE"), 547, "CK_Sales_Status");
        await Rejected(cs, InsertSale(user, revision: 0), 547, "CK_Sales_Revision_Positive");
        await Rejected(cs, InsertSale(user, "CANCELLED"), 547, "CK_Sales_Status_Audit_Consistent"); // cancelled without audit
        await Rejected(cs, InsertSale(user, cancel: $"'{user}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', N'x'"), 547, "CK_Sales_Status_Audit_Consistent"); // completed with cancel data
        await Rejected(cs, InsertSale(user, "CANCELLED", $"'{user}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', N''"), 547, "CK_Sales_Status_Audit_Consistent"); // empty reason
        await Rejected(cs, InsertSale(Guid.NewGuid()), 547, "FK_Sales_Users_CreatedByUserId");

        await StockDbChecks.ExecuteAsync(cs, InsertSale(user), Ct);
        var saleId = await StockDbChecks.ScalarAsync<long>(cs, "SELECT SaleId FROM dbo.Sales", Ct);
        await Rejected(cs, InsertLine(saleId, variants[0], qty: "0"), 547, "CK_SaleLines_Quantity_Range");
        await Rejected(cs, InsertLine(saleId, variants[0], qty: "1000000000"), 547, "CK_SaleLines_Quantity_Range");
        await Rejected(cs, InsertLine(saleId, variants[0], price: "-1"), 547, "CK_SaleLines_UnitPrice_NonNegative");
        await Rejected(cs, InsertLine(saleId, 999999), 547, "FK_SaleLines_ProductVariants_VariantId");
        await Rejected(cs, InsertLine(saleId + 1, variants[0]), 547, "FK_SaleLines_Sales_SaleId");
        await StockDbChecks.ExecuteAsync(cs, InsertLine(saleId, variants[0]), Ct);
        await Rejected(cs, InsertLine(saleId, variants[0]), 2601, "UX_SaleLines_Sale_Variant");
        await StockDbChecks.ExecuteAsync(cs, InsertLine(saleId, variants[1]), Ct);
    }

    [Fact]
    public async Task Sale_movements_follow_their_shape_and_a_movement_can_be_reversed_only_once()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, variants) = await ArrangeAsync(db, 1);
        var v = variants[0];

        await Rejected(cs, InsertMovement(user, v, "SALE", 2, 6), 547, "CK_StockMovements_Sale_Shape"); // from warehouse
        await Rejected(cs, InsertMovement(user, v, "SALE", 1, 6, refType: "OPENING_BALANCE"), 547, "CK_StockMovements_Sale_Shape");
        await Rejected(cs, InsertMovement(user, v, "SALE_REVERSAL", 6, 1), 547, "CK_StockMovements_SaleReversal_Shape"); // no reversal id
        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v, "SALE", 1, 6), Ct);
        var original = (await StockDbChecks.ScalarAsync<long>(cs, "SELECT MovementId FROM dbo.StockMovements", Ct)).ToString(CultureInfo.InvariantCulture);
        await Rejected(cs, InsertMovement(user, v, "SALE_REVERSAL", 1, 6, original), 547, "CK_StockMovements_SaleReversal_Shape"); // wrong direction
        var reversal = InsertMovement(user, v, "SALE_REVERSAL", 6, 1, original);
        await StockDbChecks.ExecuteAsync(cs, reversal, Ct);
        await Rejected(cs, reversal, 2601, "UX_StockMovements_ReversalOf");
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.StockMovements", Ct));
    }

    [Fact]
    public async Task Down_is_refused_while_sales_exist_and_otherwise_removes_the_objects_and_up_restores_them()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, _) = await ArrangeAsync(db, 1);
        await StockDbChecks.ExecuteAsync(cs, InsertSale(user), Ct);

        await using (var ctx = db.CreateContext())
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct));
            Assert.Equal(50902, ex.Number);
        }

        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.Sales", Ct)); // untouched

        await StockDbChecks.ExecuteAsync(cs, "DELETE FROM dbo.Sales", Ct);
        await using (var ctx = db.CreateContext())
        {
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        }

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name IN (N'Sales', N'SaleLines')", Ct));
        await using (var ctx = db.CreateContext())
        {
            await ctx.Database.MigrateAsync(Ct);
        }

        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name IN (N'Sales', N'SaleLines')", Ct));
    }
}
