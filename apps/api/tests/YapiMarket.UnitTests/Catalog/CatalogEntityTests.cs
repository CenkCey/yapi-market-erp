using Xunit;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.UnitTests.Catalog;

public class CatalogEntityTests
{
    private static string Len(int n) => new('x', n);

    // ---- ProductVariant ----
    [Fact]
    public void Variant_valid_construction_trims_sku_and_defaults_active()
    {
        var v = new ProductVariant(118, 3, "  CMT-GRI-25KG  ", 245.50m);
        Assert.Equal(0, v.Id); // database-generated
        Assert.Equal("CMT-GRI-25KG", v.Sku);
        Assert.Equal(118, v.ProductFamilyId);
        Assert.Equal(3, v.UnitId);
        Assert.Equal(245.50m, v.SalesPrice);
        Assert.True(v.IsActive);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Variant_rejects_empty_sku(string sku) =>
        Assert.Throws<ArgumentException>(() => new ProductVariant(1, 1, sku, 1m));

    [Fact]
    public void Variant_rejects_null_sku() =>
        Assert.Throws<ArgumentNullException>(() => new ProductVariant(1, 1, null!, 1m));

    [Fact]
    public void Variant_sku_boundary()
    {
        Assert.Equal(64, new ProductVariant(1, 1, Len(64), 1m).Sku.Length);
        Assert.Throws<ArgumentException>(() => new ProductVariant(1, 1, Len(65), 1m));
        Assert.Equal(64, new ProductVariant(1, 1, " " + Len(64) + " ", 1m).Sku.Length);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    [InlineData(1, 0)]
    [InlineData(1, -5)]
    public void Variant_rejects_non_positive_ids(int familyId, int unitId) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProductVariant(familyId, unitId, "S", 1m));

    [Fact]
    public void Variant_price_zero_and_two_decimals_accepted()
    {
        Assert.Equal(0m, new ProductVariant(1, 1, "S", 0m).SalesPrice);
        Assert.Equal(0.01m, new ProductVariant(1, 1, "S", 0.01m).SalesPrice);
        Assert.Equal(1.5m, new ProductVariant(1, 1, "S", 1.500m).SalesPrice); // trailing zeros are not extra precision
    }

    [Fact]
    public void Variant_price_max_boundary()
    {
        Assert.Equal(9999999999999999.99m, new ProductVariant(1, 1, "S", 9999999999999999.99m).SalesPrice);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProductVariant(1, 1, "S", 10000000000000000.00m));
    }

    [Fact]
    public void Variant_rejects_negative_price() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProductVariant(1, 1, "S", -0.01m));

    [Fact]
    public void Variant_rejects_three_decimal_price() =>
        Assert.Throws<ArgumentException>(() => new ProductVariant(1, 1, "S", 1.001m));

    [Fact]
    public void Variant_activate_and_deactivate()
    {
        var v = new ProductVariant(1, 1, "S", 1m);
        v.Deactivate();
        Assert.False(v.IsActive);
        v.Deactivate();
        Assert.False(v.IsActive);
        v.Activate();
        Assert.True(v.IsActive);
        Assert.False(new ProductVariant(1, 1, "S", 1m, isActive: false).IsActive);
    }

    // ---- ProductFamily ----
    [Fact]
    public void Family_valid_with_and_without_brand()
    {
        var withBrand = new ProductFamily(" Gri Çimento ", 12, 7);
        Assert.Equal("Gri Çimento", withBrand.Name);
        Assert.Equal(12, withBrand.CategoryId);
        Assert.Equal(7, withBrand.BrandId);

        var noBrand = new ProductFamily("Dökme Kum", 15);
        Assert.Null(noBrand.BrandId);
        Assert.Null(noBrand.Brand);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Family_rejects_empty_name(string name) =>
        Assert.Throws<ArgumentException>(() => new ProductFamily(name, 1));

    [Fact]
    public void Family_name_boundary()
    {
        Assert.Equal(200, new ProductFamily(Len(200), 1).Name.Length);
        Assert.Throws<ArgumentException>(() => new ProductFamily(Len(201), 1));
    }

    [Fact]
    public void Family_rejects_non_positive_category_and_brand()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProductFamily("F", 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProductFamily("F", 1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProductFamily("F", 1, -3));
    }

    // ---- Brand / Category / Unit ----
    [Fact]
    public void Brand_rules()
    {
        Assert.Equal("Akçansa", new Brand(" Akçansa ").Name);
        Assert.Equal(100, new Brand(Len(100)).Name.Length);
        Assert.Throws<ArgumentException>(() => new Brand(Len(101)));
        Assert.Throws<ArgumentException>(() => new Brand(" "));
    }

    [Fact]
    public void Category_rules()
    {
        Assert.Equal("Çimento", new Category("Çimento").Name);
        Assert.Equal(100, new Category(Len(100)).Name.Length);
        Assert.Throws<ArgumentException>(() => new Category(Len(101)));
        Assert.Throws<ArgumentException>(() => new Category(""));
    }

    [Fact]
    public void Unit_rules()
    {
        var u = new Unit(" BAG ", " Çuval ");
        Assert.Equal("BAG", u.Code);
        Assert.Equal("Çuval", u.Name);
        Assert.Equal(16, new Unit(Len(16), "n").Code.Length);
        Assert.Throws<ArgumentException>(() => new Unit(Len(17), "n"));
        Assert.Equal(50, new Unit("c", Len(50)).Name.Length);
        Assert.Throws<ArgumentException>(() => new Unit("c", Len(51)));
        Assert.Throws<ArgumentException>(() => new Unit(" ", "n"));
        Assert.Throws<ArgumentException>(() => new Unit("c", ""));
    }

    [Fact]
    public void Limits_match_adr_037()
    {
        Assert.Equal(64, CatalogLimits.SkuMaxLength);
        Assert.Equal(200, CatalogLimits.ProductFamilyNameMaxLength);
        Assert.Equal(100, CatalogLimits.BrandNameMaxLength);
        Assert.Equal(100, CatalogLimits.CategoryNameMaxLength);
        Assert.Equal(16, CatalogLimits.UnitCodeMaxLength);
        Assert.Equal(50, CatalogLimits.UnitNameMaxLength);
    }

    // ---- catalog write (ADR-047) ----
    [Fact]
    public void Variant_Update_replaces_sku_unit_and_price_but_keeps_family_and_active_flag()
    {
        var v = new ProductVariant(118, 3, "A", 1m, isActive: false);
        v.Update("  B-2 ", 9, 12.5m);
        Assert.Equal(("B-2", 9, 12.5m, 118, false), (v.Sku, v.UnitId, v.SalesPrice, v.ProductFamilyId, v.IsActive));
        Assert.Throws<ArgumentException>(() => v.Update(" ", 9, 1m));
        Assert.Throws<ArgumentException>(() => v.Update(Len(65), 9, 1m));
        Assert.Throws<ArgumentOutOfRangeException>(() => v.Update("C", 0, 1m));
        Assert.Throws<ArgumentException>(() => v.Update("C", 9, 1.234m));
    }

    [Fact]
    public void Family_Update_replaces_name_category_and_brand_and_allows_clearing_the_brand()
    {
        var f = new ProductFamily("Old", 1, 7);
        f.Update(" New ", 2, null);
        Assert.Equal(("New", 2, (int?)null), (f.Name, f.CategoryId, f.BrandId));
        Assert.Throws<ArgumentException>(() => f.Update("", 2, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => f.Update("N", 2, 0));
    }

    [Fact]
    public void Brand_Rename_trims_and_rejects_blank_or_too_long_names()
    {
        var b = new Brand("A");
        b.Rename("  Akcansa ");
        Assert.Equal("Akcansa", b.Name);
        Assert.Throws<ArgumentException>(() => b.Rename("  "));
        Assert.Throws<ArgumentException>(() => b.Rename(Len(101)));
    }
}
