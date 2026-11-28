using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Catalog;
using YapiMarket.Domain.Catalog;
using YapiMarket.Infrastructure.Catalog;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>CatalogQueries against a throwaway LocalDB database (seeded demo data, ids 10001..10008 in insert order).</summary>
[Trait("Category", "LocalDb")]
public sealed class CatalogQueriesLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Cim42 = 10001, Cim32 = 10002, Boya15 = 10003, Boya25 = 10004, Matkap = 10005, Vida = 10006, Kum = 10007, BoyaKirik = 10008;

    private static readonly int[] AllIdsAsc = { Cim42, Cim32, Boya15, Boya25, Matkap, Vida, Kum, BoyaKirik };

    private static async Task<int[]> Ids(CatalogQueries q, VariantListQuery query)
        => (await q.ListVariantsAsync(query, Ct)).Items.Select(i => i.VariantId).ToArray();

    // ---------- by id ----------

    [Fact]
    public async Task GetById_returns_active_variant_with_unit_family_brand_category()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var v = await new CatalogQueries(ctx).GetVariantByIdAsync(Cim42, Ct);
        Assert.NotNull(v);
        Assert.Equal("CIM-PC-42-50KG", v.Sku);
        Assert.Equal(215.50m, v.SalesPrice);
        Assert.True(v.IsActive);
        Assert.Equal("BAG", v.Unit.Code);
        Assert.Equal("Çuval", v.Unit.Name);
        Assert.Equal("Portland Çimento", v.ProductFamily.Name);
        Assert.Equal("Nuh Çimento", v.ProductFamily.Brand!.Name);
        Assert.Equal("Çimento", v.ProductFamily.Category.Name);
        Assert.Empty(ctx.ChangeTracker.Entries());
    }

    [Fact]
    public async Task GetById_returns_inactive_variant()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var v = await new CatalogQueries(ctx).GetVariantByIdAsync(BoyaKirik, Ct);
        Assert.NotNull(v);
        Assert.False(v.IsActive);
    }

    [Fact]
    public async Task GetById_returns_null_when_missing()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        Assert.Null(await new CatalogQueries(ctx).GetVariantByIdAsync(999999, Ct));
        Assert.Null(await new CatalogQueries(ctx).GetVariantByIdAsync(int.MaxValue, Ct));
    }

    [Fact]
    public async Task GetById_brandless_family_has_null_brand()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var v = await new CatalogQueries(ctx).GetVariantByIdAsync(Kum, Ct);
        Assert.NotNull(v);
        Assert.Null(v.ProductFamily.Brand);
        Assert.Equal("Agrega", v.ProductFamily.Category.Name);
        Assert.Equal("KG", v.Unit.Code);
    }

    // ---------- variants list ----------

    [Fact]
    public async Task Variants_default_sort_is_id_ascending_and_echoes_paging()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var r = await new CatalogQueries(ctx).ListVariantsAsync(new VariantListQuery(), Ct);
        Assert.Equal(AllIdsAsc, r.Items.Select(i => i.VariantId));
        Assert.Equal(8, r.TotalCount);
        Assert.Equal(1, r.Page);
        Assert.Equal(25, r.PageSize);
        var list = r.Items.Single(i => i.VariantId == Vida);
        Assert.Null(list.ProductFamily.Brand);
        Assert.Equal("Hırdavat", list.ProductFamily.Category.Name);
    }

    [Fact]
    public async Task Variants_id_sort_descending()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var ids = await Ids(new CatalogQueries(ctx), new VariantListQuery(sort: new VariantSort(VariantSortField.VariantId, SortDirection.Descending)));
        Assert.Equal(AllIdsAsc.Reverse(), ids);
    }

    [Theory]
    [InlineData(SortDirection.Ascending)]
    [InlineData(SortDirection.Descending)]
    public async Task Variants_price_sort_with_equal_prices_uses_id_ascending_tiebreak(SortDirection dir)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var fam = await ctx.ProductFamilies.FirstAsync(Ct);
        var unit = await ctx.Units.FirstAsync(Ct);
        ctx.ProductVariants.AddRange(
            new ProductVariant(fam.Id, unit.Id, "DUP-PRICE-B", 215.50m),
            new ProductVariant(fam.Id, unit.Id, "DUP-PRICE-A", 215.50m));
        await ctx.SaveChangesAsync(Ct);

        var r = await new CatalogQueries(ctx).ListVariantsAsync(
            new VariantListQuery(sort: new VariantSort(VariantSortField.SalesPrice, dir)), Ct);
        var priced = r.Items.Where(i => i.SalesPrice == 215.50m).Select(i => i.VariantId).ToArray();
        Assert.Equal(new[] { Cim42, 10009, 10010 }, priced); // always id ascending within equal prices
        var prices = r.Items.Select(i => i.SalesPrice).ToArray();
        Assert.Equal(dir == SortDirection.Ascending ? prices.OrderBy(p => p) : prices.OrderByDescending(p => p), prices);
        Assert.Equal(dir == SortDirection.Ascending ? Kum : Matkap, r.Items[0].VariantId);
    }

    [Theory]
    [InlineData(SortDirection.Ascending)]
    [InlineData(SortDirection.Descending)]
    public async Task Variants_sku_sort(SortDirection dir)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var r = await new CatalogQueries(ctx).ListVariantsAsync(new VariantListQuery(sort: new VariantSort(VariantSortField.Sku, dir)), Ct);
        var expected = new[] // ascending by SKU in Latin1 case-insensitive order
        {
            "BOY-IC-BEYAZ-15L", "BOY-IC-BEYAZ-2.5L", "BOY-IC-KIRIK-BEYAZ-7.5L", "CIM-PC-32-25KG", "CIM-PC-42-50KG",
            "KUM-DOKME-INSAAT", "MTK-BSH-GSB13RE", "VDA-AHS-4X40",
        };
        Assert.Equal(dir == SortDirection.Ascending ? expected : expected.Reverse(), r.Items.Select(i => i.Sku));
    }

    [Theory]
    [InlineData(SortDirection.Ascending)]
    [InlineData(SortDirection.Descending)]
    public async Task Variants_family_name_sort_uses_turkish_collation_and_id_tiebreak(SortDirection dir)
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var r = await new CatalogQueries(ctx).ListVariantsAsync(
            new VariantListQuery(sort: new VariantSort(VariantSortField.ProductFamilyName, dir)), Ct);
        // Family names asc (Turkish): Ahşap Vidası, Darbeli Matkap, Dökme Kum, İç Cephe Silikonlu Boya, Portland Çimento
        var ascFamilies = new[] { "Ahşap Vidası", "Darbeli Matkap", "Dökme Kum", "İç Cephe Silikonlu Boya", "Portland Çimento" };
        var names = r.Items.Select(i => i.ProductFamily.Name).Distinct().ToArray();
        Assert.Equal(dir == SortDirection.Ascending ? ascFamilies : ascFamilies.Reverse(), names);
        // within one family (same name) ids ascend regardless of direction
        var boya = r.Items.Where(i => i.ProductFamily.Name == "İç Cephe Silikonlu Boya").Select(i => i.VariantId).ToArray();
        Assert.Equal(new[] { Boya15, Boya25, BoyaKirik }, boya);
    }

    [Fact]
    public async Task Categories_report_family_count()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        ctx.Categories.Add(new Category("Boş"));
        await ctx.SaveChangesAsync(Ct);
        var r = await new CatalogQueries(ctx).ListCategoriesAsync(new CategoryListQuery(), Ct);
        Assert.Equal(1, r.Items.Single(i => i.Name == "Boya").FamilyCount);
        Assert.Equal(2, r.Items.Single(i => i.Name == "Hırdavat").FamilyCount);
        Assert.Equal(0, r.Items.Single(i => i.Name == "Boş").FamilyCount);
    }

    [Fact]
    public async Task Variants_filters_each_and_combined()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var q = new CatalogQueries(ctx);
        var boyaCat = await ctx.Categories.SingleAsync(c => c.Name == "Boya", Ct);
        var hirdavat = await ctx.Categories.SingleAsync(c => c.Name == "Hırdavat", Ct);
        var filli = await ctx.Brands.SingleAsync(b => b.Name == "Filli Boya", Ct);
        var bosch = await ctx.Brands.SingleAsync(b => b.Name == "Bosch", Ct);
        var boyaFam = await ctx.ProductFamilies.SingleAsync(f => f.Name == "İç Cephe Silikonlu Boya", Ct);

        Assert.Equal(new[] { Boya15, Boya25, BoyaKirik }, await Ids(q, new VariantListQuery(categoryId: boyaCat.Id)));
        Assert.Equal(new[] { Matkap, Vida }, await Ids(q, new VariantListQuery(categoryId: hirdavat.Id))); // exact, includes brandless
        Assert.Equal(new[] { Boya15, Boya25, BoyaKirik }, await Ids(q, new VariantListQuery(brandId: filli.Id)));
        Assert.Equal(new[] { Matkap }, await Ids(q, new VariantListQuery(brandId: bosch.Id))); // never matches brandless Vida
        Assert.Equal(new[] { Boya15, Boya25, BoyaKirik }, await Ids(q, new VariantListQuery(productFamilyId: boyaFam.Id)));
        Assert.Equal(new[] { Matkap }, await Ids(q, new VariantListQuery(categoryId: hirdavat.Id, brandId: bosch.Id)));
        Assert.Empty(await Ids(q, new VariantListQuery(categoryId: boyaCat.Id, brandId: bosch.Id))); // AND, no match
        Assert.Equal(new[] { Boya15, Boya25 }, await Ids(q, new VariantListQuery(categoryId: boyaCat.Id, brandId: filli.Id, productFamilyId: boyaFam.Id, isActive: true)));
        Assert.Equal(new[] { BoyaKirik }, await Ids(q, new VariantListQuery(categoryId: boyaCat.Id, isActive: false)));
    }

    [Fact]
    public async Task Variants_isActive_true_false_null()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var q = new CatalogQueries(ctx);
        Assert.Equal(AllIdsAsc.Where(i => i != BoyaKirik), await Ids(q, new VariantListQuery(isActive: true)));
        Assert.Equal(new[] { BoyaKirik }, await Ids(q, new VariantListQuery(isActive: false)));
        Assert.Equal(AllIdsAsc, await Ids(q, new VariantListQuery(isActive: null)));
    }

    [Fact]
    public async Task Variants_unknown_filter_ids_give_empty_page_with_zero_total()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var q = new CatalogQueries(ctx);
        foreach (var query in new[]
        {
            new VariantListQuery(categoryId: 99999),
            new VariantListQuery(brandId: 99999),
            new VariantListQuery(productFamilyId: 99999),
        })
        {
            var r = await q.ListVariantsAsync(query, Ct);
            Assert.Empty(r.Items);
            Assert.Equal(0, r.TotalCount);
        }
    }

    [Fact]
    public async Task Variants_paging_pages_beyond_last_and_huge_page()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var q = new CatalogQueries(ctx);

        var p1 = await q.ListVariantsAsync(new VariantListQuery(page: 1, pageSize: 3), Ct);
        var p3 = await q.ListVariantsAsync(new VariantListQuery(page: 3, pageSize: 3), Ct);
        Assert.Equal(new[] { Cim42, Cim32, Boya15 }, p1.Items.Select(i => i.VariantId));
        Assert.Equal(new[] { Kum, BoyaKirik }, p3.Items.Select(i => i.VariantId));
        Assert.Equal(8, p3.TotalCount);
        Assert.Equal(3, p3.Page);
        Assert.Equal(3, p3.PageSize);

        var beyond = await q.ListVariantsAsync(new VariantListQuery(page: 4, pageSize: 3), Ct);
        Assert.Empty(beyond.Items);
        Assert.Equal(8, beyond.TotalCount);

        var huge = await q.ListVariantsAsync(new VariantListQuery(page: int.MaxValue, pageSize: 100), Ct);
        Assert.Empty(huge.Items);
        Assert.Equal(8, huge.TotalCount);
        Assert.Equal(int.MaxValue, huge.Page);
        Assert.Equal(100, huge.PageSize);

        var max = await q.ListVariantsAsync(new VariantListQuery(page: 1, pageSize: 100), Ct);
        Assert.Equal(8, max.Items.Count);
        var one = await q.ListVariantsAsync(new VariantListQuery(page: 8, pageSize: 1), Ct);
        Assert.Equal(new[] { BoyaKirik }, one.Items.Select(i => i.VariantId));
    }

    // ---------- categories / brands / units ----------

    [Fact]
    public async Task Categories_default_name_asc_desc_id_and_paging_with_turkish_order()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        ctx.Categories.AddRange(
            new Category("Zemin"), new Category("İnce"), new Category("Işık"), new Category("Ilgaz"),
            new Category("Çivi"), new Category("Cam"), new Category("Şap"), new Category("Sac"));
        await ctx.SaveChangesAsync(Ct);
        var q = new CatalogQueries(ctx);
        // Turkish: C < Ç < I(ı) group < İ(i) group < S < Ş < Z.
        var asc = new[] { "Cam", "Çivi", "Ilgaz", "Işık", "İnce", "Sac", "Şap", "Zemin" };
        var r = await q.ListCategoriesAsync(new CategoryListQuery(), Ct);
        Assert.Equal(asc, r.Items.Select(i => i.Name));
        Assert.Equal(8, r.TotalCount);

        var d = await q.ListCategoriesAsync(new CategoryListQuery(sort: new CategorySort(CategorySortField.Name, SortDirection.Descending)), Ct);
        Assert.Equal(new[] { "Zemin", "Şap", "Sac", "İnce", "Işık", "Ilgaz", "Çivi", "Cam" }, d.Items.Select(i => i.Name));

        var byId = await q.ListCategoriesAsync(new CategoryListQuery(sort: new CategorySort(CategorySortField.CategoryId, SortDirection.Descending)), Ct);
        Assert.Equal(byId.Items.Select(i => i.CategoryId).OrderByDescending(x => x), byId.Items.Select(i => i.CategoryId));

        var p = await q.ListCategoriesAsync(new CategoryListQuery(page: 2, pageSize: 4), Ct);
        Assert.Equal(new[] { "İnce", "Sac", "Şap", "Zemin" }, p.Items.Select(i => i.Name));
        var huge = await q.ListCategoriesAsync(new CategoryListQuery(page: int.MaxValue, pageSize: 100), Ct);
        Assert.Empty(huge.Items);
        Assert.Equal(8, huge.TotalCount);
    }

    [Fact]
    public async Task Brands_default_desc_id_paging()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        ctx.Brands.Add(new Brand("İşbir"));
        ctx.Brands.Add(new Brand("Ihlamur"));
        await ctx.SaveChangesAsync(Ct);
        var q = new CatalogQueries(ctx);
        var asc = new[] { "Bosch", "Filli Boya", "Ihlamur", "İşbir", "Nuh Çimento" };
        Assert.Equal(asc, (await q.ListBrandsAsync(new BrandListQuery(), Ct)).Items.Select(i => i.Name));
        Assert.Equal(asc.Reverse(), (await q.ListBrandsAsync(new BrandListQuery(sort: new BrandSort(BrandSortField.Name, SortDirection.Descending)), Ct)).Items.Select(i => i.Name));
        var byId = (await q.ListBrandsAsync(new BrandListQuery(sort: new BrandSort(BrandSortField.BrandId, SortDirection.Ascending)), Ct)).Items;
        Assert.Equal(byId.Select(b => b.BrandId).OrderBy(x => x), byId.Select(b => b.BrandId));
        var page2 = await q.ListBrandsAsync(new BrandListQuery(page: 2, pageSize: 2), Ct);
        Assert.Equal(new[] { "Ihlamur", "İşbir" }, page2.Items.Select(i => i.Name));
        Assert.Equal(5, page2.TotalCount);
        Assert.Empty((await q.ListBrandsAsync(new BrandListQuery(page: 4, pageSize: 2), Ct)).Items);
    }

    [Fact]
    public async Task Units_sorts_by_code_name_id_and_paging()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(seed: true, ct: Ct);
        await using var ctx = db.CreateContext();
        var q = new CatalogQueries(ctx);
        // seed: PCS/Adet, KG/Kilogram, M/Metre, BAG/Çuval
        Assert.Equal(new[] { "BAG", "KG", "M", "PCS" }, (await q.ListUnitsAsync(new UnitListQuery(), Ct)).Items.Select(i => i.Code));
        Assert.Equal(new[] { "PCS", "M", "KG", "BAG" },
            (await q.ListUnitsAsync(new UnitListQuery(sort: new UnitSort(UnitSortField.Code, SortDirection.Descending)), Ct)).Items.Select(i => i.Code));
        Assert.Equal(new[] { "Adet", "Çuval", "Kilogram", "Metre" },
            (await q.ListUnitsAsync(new UnitListQuery(sort: new UnitSort(UnitSortField.Name, SortDirection.Ascending)), Ct)).Items.Select(i => i.Name));
        Assert.Equal(new[] { "PCS", "KG", "M", "BAG" },
            (await q.ListUnitsAsync(new UnitListQuery(sort: new UnitSort(UnitSortField.UnitId, SortDirection.Ascending)), Ct)).Items.Select(i => i.Code));
        var p = await q.ListUnitsAsync(new UnitListQuery(page: 2, pageSize: 3), Ct);
        Assert.Equal(new[] { "PCS" }, p.Items.Select(i => i.Code));
        Assert.Equal(4, p.TotalCount);
    }
}
