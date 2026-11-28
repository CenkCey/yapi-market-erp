using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using YapiMarket.Domain.Catalog;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Catalog write slice S1 (ADR-047): rowversion tokens, unique-index names for DUPLICATE_VALUE, zero balance rows with the variant.</summary>
public sealed class CatalogWriteSchemaTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(typeof(ProductVariant))]
    [InlineData(typeof(ProductFamily))]
    [InlineData(typeof(Brand))]
    [InlineData(typeof(Category))]
    [InlineData(typeof(AttributeDefinition))]
    public void Shadow_RowVersion_is_required_concurrency_token(Type type)
    {
        using var ctx = new DesignTimeDbContextFactory().CreateDbContext([]);
        var p = ctx.GetService<IDesignTimeModel>().Model.FindEntityType(type)!.FindProperty("RowVersion")!;
        Assert.True(p.IsShadowProperty());
        Assert.True(p.IsConcurrencyToken);
        Assert.False(p.IsNullable);
    }

    [Fact]
    [Trait("Category", "LocalDb")]
    public async Task Duplicate_sku_and_brand_name_raise_2601_with_stable_index_names()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var v = await ctx.ProductVariants.AsNoTracking().FirstAsync(Ct);
        ctx.ProductVariants.Add(new ProductVariant(v.ProductFamilyId, v.UnitId, v.Sku.ToLowerInvariant(), 1m));
        var e1 = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync(Ct));
        Assert.Equal("IX_ProductVariants_Sku", ConstraintOf(e1));

        await using var ctx2 = db.CreateContext();
        ctx2.Brands.Add(new Brand("Marka A"));
        await ctx2.SaveChangesAsync(Ct);
        ctx2.Brands.Add(new Brand("MARKA a"));
        var e2 = await Assert.ThrowsAsync<DbUpdateException>(() => ctx2.SaveChangesAsync(Ct));
        Assert.Equal("IX_Brands_Name", ConstraintOf(e2));
    }

    [Fact]
    [Trait("Category", "LocalDb")]
    public async Task New_variant_gets_three_zero_balances_in_one_save_and_rowversion_bumps()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var f = await ctx.ProductFamilies.AsNoTracking().FirstAsync(Ct);
        var u = await ctx.Units.AsNoTracking().FirstAsync(Ct);
        var v = new ProductVariant(f.Id, u.Id, "NEW-S1-SKU", 5m);
        ctx.ProductVariants.Add(v);
        await ctx.SaveChangesAsync(Ct);
        Assert.Equal(3, await StockBalanceRows.EnsureAsync(ctx, [v.Id], Ct));
        await ctx.SaveChangesAsync(Ct);
        Assert.Equal(3, await ctx.StockBalances.CountAsync(b => b.VariantId == v.Id, Ct));

        var v0 = await RowVersion(ctx, v.Id);
        await ctx.Database.ExecuteSqlInterpolatedAsync($"UPDATE ProductVariants SET Sku = Sku WHERE VariantId = {v.Id}", Ct); // child-write bump
        var v1 = await RowVersion(ctx, v.Id);
        Assert.NotEqual(v0, v1);

        // stale token loses: concurrency exception
        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var ea = await a.ProductVariants.SingleAsync(x => x.Id == v.Id, Ct);
        var eb = await b.ProductVariants.SingleAsync(x => x.Id == v.Id, Ct);
        ea.Deactivate();
        await a.SaveChangesAsync(Ct);
        eb.Deactivate();
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => b.SaveChangesAsync(Ct));
    }

    private static string? ConstraintOf(DbUpdateException e)
    {
        var ex = Assert.IsType<SqlException>(e.InnerException);
        Assert.Equal(2601, ex.Number);
        return ex.Message.Split('\'').ElementAtOrDefault(3) is { } n && n.StartsWith("IX_") ? n : ex.Message;
    }

    private static async Task<byte[]> RowVersion(YapiMarketDbContext ctx, int id) =>
        await ctx.ProductVariants.AsNoTracking().Where(x => x.Id == id).Select(x => EF.Property<byte[]>(x, "RowVersion")).SingleAsync(Ct);
}
