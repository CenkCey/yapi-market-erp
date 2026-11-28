using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Domain.Catalog;
using YapiMarket.Infrastructure.Persistence.Seed;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// Require SQL Server LocalDB. Excluded from the default run with
/// <c>-- --filter-not-trait "Category=LocalDb"</c>; run explicitly with <c>--filter-trait "Category=LocalDb"</c>.
/// Each test creates and drops its own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class CatalogLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migration_applies_and_seed_round_trips_including_null_brand()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();

        var kum = await ctx.ProductVariants.Include(v => v.ProductFamily).ThenInclude(f => f.Brand)
            .Include(v => v.Unit).SingleAsync(v => v.Sku == "KUM-DOKME-INSAAT", Ct);
        Assert.Null(kum.ProductFamily.Brand);
        Assert.Null(kum.ProductFamily.BrandId);
        Assert.Equal(1.85m, kum.SalesPrice);
        Assert.Equal("KG", kum.Unit.Code);

        Assert.Equal(8, await ctx.ProductVariants.CountAsync(Ct));
        Assert.Equal(1, await ctx.ProductVariants.CountAsync(v => !v.IsActive, Ct));
        Assert.Equal(4, await ctx.Units.CountAsync(Ct));
        Assert.Equal(5, await ctx.ProductFamilies.CountAsync(Ct));
    }

    [Fact]
    public async Task Seeder_is_idempotent()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        Assert.False(await DemoCatalogSeeder.SeedAsync(ctx, Ct));
        Assert.Equal(8, await ctx.ProductVariants.CountAsync(Ct));
    }

    [Fact]
    public async Task VariantIds_come_from_sequence_starting_at_10001_without_gaps()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var ids = await ctx.ProductVariants.OrderBy(v => v.Id).Select(v => v.Id).ToListAsync(Ct);
        Assert.Equal(Enumerable.Range(10001, 8), ids);
    }

    [Fact]
    public async Task Sequence_is_int_no_cache_min_1()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var conn = new SqlConnection(db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT t.name, s.is_cached, CAST(s.minimum_value AS bigint), CAST(s.start_value AS bigint), s.is_cycling
            FROM sys.sequences s JOIN sys.types t ON t.user_type_id = s.user_type_id WHERE s.name = N'VariantIdSequence'";
        await using var r = await cmd.ExecuteReaderAsync(Ct);
        Assert.True(await r.ReadAsync(Ct));
        Assert.Equal("int", r.GetString(0));
        Assert.False(r.GetBoolean(1));
        Assert.Equal(1L, r.GetInt64(2));
        Assert.Equal(10001L, r.GetInt64(3));
        Assert.False(r.GetBoolean(4));
    }

    [Fact]
    public async Task VariantId_column_is_not_identity()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var conn = new SqlConnection(db.ConnectionString);
        await conn.OpenAsync(Ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT is_identity FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ProductVariants') AND name = N'VariantId'";
        Assert.False((bool)(await cmd.ExecuteScalarAsync(Ct))!);
    }

    [Fact]
    public async Task Duplicate_sku_violates_unique_index_case_insensitively()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var family = await ctx.ProductFamilies.FirstAsync(Ct);
        var unit = await ctx.Units.FirstAsync(Ct);
        ctx.ProductVariants.Add(new ProductVariant(family.Id, unit.Id, "vda-ahs-4x40", 1.00m));
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => ctx.SaveChangesAsync(Ct));
        Assert.IsType<SqlException>(ex.InnerException);
        Assert.Contains("IX_ProductVariants_Sku", ex.InnerException!.Message);
    }

    [Fact]
    public async Task Raw_sql_negative_sales_price_is_rejected_and_zero_is_accepted()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        const string insert = @"INSERT INTO ProductVariants (ProductFamilyId, UnitId, Sku, SalesPrice, IsActive)
            SELECT TOP 1 f.Id, u.Id, {0}, {1}, 1 FROM ProductFamilies f CROSS JOIN Units u";
        var ex = await Assert.ThrowsAsync<SqlException>(
            () => ctx.Database.ExecuteSqlRawAsync(insert, new object[] { "NEG-PRICE", -0.01m }, Ct));
        Assert.Equal(547, ex.Number);
        Assert.Contains("CK_ProductVariants_SalesPrice_NonNegative", ex.Message);

        Assert.Equal(1, await ctx.Database.ExecuteSqlRawAsync(insert, new object[] { "ZERO-PRICE", 0.00m }, Ct));
    }

    [Fact]
    public async Task Deleting_referenced_category_is_rejected()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var ex = await Assert.ThrowsAsync<SqlException>(
            () => ctx.Database.ExecuteSqlRawAsync("DELETE FROM Categories WHERE Name = N'Boya'", Ct));
        Assert.Equal(547, ex.Number); // FK constraint violation
    }

    [Fact]
    public async Task Turkish_name_sort_distinguishes_dotted_and_dotless_i()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        ctx.Categories.AddRange(new Category("Zemin"), new Category("İnce"), new Category("Işık"), new Category("Ilgaz"));
        await ctx.SaveChangesAsync(Ct);
        var names = await ctx.Categories.OrderBy(c => c.Name).Select(c => c.Name).ToListAsync(Ct);
        // Turkish alphabet order: ... ı (dotless: I, Ilgaz, Işık) < i (dotted: İnce) ... < z
        Assert.Equal(new[] { "Ilgaz", "Işık", "İnce", "Zemin" }, names);
    }
}
