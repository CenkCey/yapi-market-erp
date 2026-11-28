using Microsoft.EntityFrameworkCore;
using YapiMarket.Domain.Catalog;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Catalog slices S4 and S5 (ADR-047): AddShelvesAndStockPolicy mapping, index names, CHECKs, no cascade, policy round trip.</summary>
public sealed class CatalogShelfSchemaTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Category", "LocalDb")]
    public async Task Shelf_code_is_unique_by_index_name_and_case_insensitive()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        ctx.Set<Shelf>().Add(new Shelf("A-01", "Raf"));
        await ctx.SaveChangesAsync(Ct);

        await using var ctx2 = db.CreateContext();
        ctx2.Set<Shelf>().Add(new Shelf("a-01", "Baska"));
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => ctx2.SaveChangesAsync(Ct));
        Assert.Contains("IX_Shelves_Code", e.InnerException!.Message);
    }

    [Fact]
    [Trait("Category", "LocalDb")]
    public async Task Only_one_open_assignment_per_variant_history_is_kept_and_deletes_are_blocked()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var variantId = (await StockTestData.AddVariantsAsync(ctx, 1, ct: Ct))[0];
        var s1 = new Shelf("S-1", "Bir");
        var s2 = new Shelf("S-2", "Iki");
        ctx.Set<Shelf>().AddRange(s1, s2);
        await ctx.SaveChangesAsync(Ct);
        var now = DateTimeOffset.UtcNow;
        var first = new VariantShelfAssignment(variantId, s1.Id, now);
        ctx.Set<VariantShelfAssignment>().Add(first);
        await ctx.SaveChangesAsync(Ct);

        await using var dup = db.CreateContext();
        dup.Set<VariantShelfAssignment>().Add(new VariantShelfAssignment(variantId, s2.Id, now));
        var e1 = await Assert.ThrowsAsync<DbUpdateException>(() => dup.SaveChangesAsync(Ct));
        Assert.Contains("UX_VariantShelfAssignments_Current", e1.InnerException!.Message);

        first.End(now.AddMinutes(1));
        ctx.Set<VariantShelfAssignment>().Add(new VariantShelfAssignment(variantId, s2.Id, now.AddMinutes(1)));
        await ctx.SaveChangesAsync(Ct);
        await using var read = db.CreateContext();
        Assert.Equal(2, await read.Set<VariantShelfAssignment>().CountAsync(a => a.VariantId == variantId, Ct));

        // CHECK: a period cannot end before it starts (the domain guard is bypassed with SQL).
        var e2 = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => read.Database.ExecuteSqlAsync(
            $"UPDATE dbo.VariantShelfAssignments SET EndedAt = DATEADD(day, -1, AssignedAt) WHERE EndedAt IS NOT NULL", Ct));
        Assert.Contains("CK_VariantShelfAssignments_Period", e2.Message);

        // No cascade: a shelf with assignments cannot be deleted.
        await using var del = db.CreateContext();
        var e3 = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => del.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Shelves", Ct));
        Assert.Contains("FK_VariantShelfAssignments_Shelves_ShelfId", e3.Message);
    }

    [Fact]
    [Trait("Category", "LocalDb")]
    public async Task Stock_policy_round_trips_and_its_checks_hold()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var variantId = (await StockTestData.AddVariantsAsync(ctx, 1, ct: Ct))[0];

        var variant = await ctx.ProductVariants.SingleAsync(v => v.Id == variantId, Ct);
        Assert.Null(variant.ShelfMinimum); // existing and new rows start unset (A5)
        variant.SetStockPolicy(1.5m, 30m, 100m, 400m);
        await ctx.SaveChangesAsync(Ct);

        await using var read = db.CreateContext();
        var loaded = await read.ProductVariants.AsNoTracking().SingleAsync(v => v.Id == variantId, Ct);
        Assert.Equal((1.5m, 30m, 100m, 400m), (loaded.ShelfMinimum, loaded.ShelfRequestQuantity, loaded.WarehouseMinimum, loaded.TargetStock));

        var e1 = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => read.Database.ExecuteSqlAsync(
            $"UPDATE dbo.ProductVariants SET ShelfRequestQuantity = 0 WHERE VariantId = {variantId}", Ct));
        Assert.Contains("CK_ProductVariants_ShelfRequestQuantity_Positive", e1.Message);
        var e2 = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => read.Database.ExecuteSqlAsync(
            $"UPDATE dbo.ProductVariants SET TargetStock = -1 WHERE VariantId = {variantId}", Ct));
        Assert.Contains("CK_ProductVariants_StockPolicy_NonNegative", e2.Message);
    }
}
