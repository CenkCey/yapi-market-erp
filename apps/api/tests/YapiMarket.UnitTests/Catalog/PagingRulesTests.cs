using YapiMarket.Application.Catalog;

namespace YapiMarket.UnitTests.Catalog;

public class PagingRulesTests
{
    [Fact]
    public void Constants_match_contract()
    {
        Assert.Equal(1, PagingRules.DefaultPage);
        Assert.Equal(25, PagingRules.DefaultPageSize);
        Assert.Equal(100, PagingRules.MaxPageSize);
        Assert.Equal(int.MaxValue, PagingRules.MaxPage);
    }

    [Theory]
    [InlineData(1, 25, 0L)]
    [InlineData(2, 25, 25L)]
    [InlineData(5, 100, 400L)]
    public void Offset_is_page_minus_one_times_size(int page, int size, long expected) =>
        Assert.Equal(expected, PagingRules.GetOffset(page, size));

    [Fact]
    public void Max_page_does_not_overflow()
    {
        long offset = PagingRules.GetOffset(int.MaxValue, 100);
        Assert.Equal(2147483646L * 100, offset);
        Assert.True(PagingRules.ExceedsInt32Offset(int.MaxValue, 100));
        Assert.False(PagingRules.ExceedsInt32Offset(int.MaxValue, 1)); // offset 2147483646 still fits int32
    }

    [Fact]
    public void Offset_that_fits_int32_is_not_flagged() =>
        Assert.False(PagingRules.ExceedsInt32Offset(2, 100));

    [Theory]
    [InlineData(0, 25)]
    [InlineData(-1, 25)]
    [InlineData(1, 0)]
    [InlineData(1, 101)]
    [InlineData(1, -5)]
    public void Invalid_values_throw(int page, int size) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => PagingRules.GetOffset(page, size));

    [Theory]
    [InlineData(1, 1)]
    [InlineData(int.MaxValue, 100)]
    public void Bounds_are_accepted(int page, int size) => PagingRules.Validate(page, size);
}

public class CatalogQueryDefaultsTests
{
    [Fact]
    public void Variant_defaults()
    {
        var q = new VariantListQuery();
        Assert.Equal(1, q.Page);
        Assert.Equal(25, q.PageSize);
        Assert.Equal(new VariantSort(VariantSortField.VariantId, SortDirection.Ascending), q.Sort);
        Assert.Null(q.CategoryId);
        Assert.Null(q.BrandId);
        Assert.Null(q.ProductFamilyId);
        Assert.Null(q.IsActive);
        Assert.Equal(0L, q.Offset);
    }

    [Fact]
    public void Other_defaults()
    {
        Assert.Equal(new CategorySort(CategorySortField.Name, SortDirection.Ascending), new CategoryListQuery().Sort);
        Assert.Equal(new BrandSort(BrandSortField.Name, SortDirection.Ascending), new BrandListQuery().Sort);
        Assert.Equal(new UnitSort(UnitSortField.Code, SortDirection.Ascending), new UnitListQuery().Sort);
    }

    [Fact]
    public void Constructors_guard_paging()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new VariantListQuery(page: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CategoryListQuery(pageSize: 101));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BrandListQuery(pageSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UnitListQuery(page: -1));
    }

    [Fact]
    public void Max_page_query_offset_is_long() =>
        Assert.Equal(2147483646L * 25, new VariantListQuery(page: int.MaxValue).Offset);
}
