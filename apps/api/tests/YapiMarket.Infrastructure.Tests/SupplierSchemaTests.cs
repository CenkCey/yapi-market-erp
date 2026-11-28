using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Domain.Catalog;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>ADR-050 S1: AddSuppliers mapping, index names, one default per variant, no cascade, runtime grants (v10).</summary>
public sealed class SupplierSchemaTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Category", "LocalDb")]
    public async Task Supplier_code_is_unique_by_index_name_and_case_insensitive_and_optional_members_round_trip()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var s = new Supplier("TED-1", "Çelik Hırdavat", null, "555", "a@b.example", "Ankara");
        ctx.Set<Supplier>().Add(s);
        await ctx.SaveChangesAsync(Ct);

        await using var read = db.CreateContext();
        var loaded = await read.Set<Supplier>().AsNoTracking().SingleAsync(x => x.Id == s.Id, Ct);
        Assert.Equal(("TED-1", "Çelik Hırdavat", null, "555", "a@b.example", "Ankara", true), (loaded.Code, loaded.Name, loaded.ContactName, loaded.Phone, loaded.Email, loaded.Address, loaded.IsActive));

        ctx.Set<Supplier>().Add(new Supplier("ted-1", "Baska", null, null, null, null));
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync(Ct));
        Assert.Contains("IX_Suppliers_Code", e.InnerException!.Message);
    }

    [Fact]
    [Trait("Category", "LocalDb")]
    public async Task At_most_one_default_per_variant_a_pair_is_unique_and_deletes_of_mapped_rows_are_blocked()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var variantId = (await StockTestData.AddVariantsAsync(ctx, 1, ct: Ct))[0];
        var a = new Supplier("A", "A", null, null, null, null);
        var b = new Supplier("B", "B", null, null, null, null);
        ctx.Set<Supplier>().AddRange(a, b);
        await ctx.SaveChangesAsync(Ct);
        ctx.Set<VariantSupplier>().Add(new VariantSupplier(variantId, a.Id, true));
        ctx.Set<VariantSupplier>().Add(new VariantSupplier(variantId, b.Id, false));
        await ctx.SaveChangesAsync(Ct);

        await using var second = db.CreateContext();
        await second.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.VariantSuppliers SET IsDefault = 0 WHERE VariantId = {variantId}", Ct);
        await second.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.VariantSuppliers SET IsDefault = 1 WHERE VariantId = {variantId} AND SupplierId = {a.Id}", Ct);
        var twoDefaults = await Assert.ThrowsAsync<SqlException>(() => second.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE dbo.VariantSuppliers SET IsDefault = 1 WHERE VariantId = {variantId} AND SupplierId = {b.Id}", Ct));
        Assert.Contains("UX_VariantSuppliers_Default", twoDefaults.Message);

        await using var dup = db.CreateContext();
        dup.Set<VariantSupplier>().Add(new VariantSupplier(variantId, a.Id, false));
        await Assert.ThrowsAsync<DbUpdateException>(() => dup.SaveChangesAsync(Ct)); // composite primary key

        var e = await Assert.ThrowsAsync<SqlException>(() => second.Database.ExecuteSqlRawAsync("DELETE FROM dbo.Suppliers", Ct));
        Assert.Contains("FK_VariantSuppliers_Suppliers_SupplierId", e.Message);
        var e2 = await Assert.ThrowsAsync<SqlException>(() => second.Database.ExecuteSqlRawAsync("DELETE FROM dbo.ProductVariants", Ct));
        Assert.Contains("FK_", e2.Message);
    }
}
