namespace YapiMarket.Application.Catalog;

// Query models. Callers pass already-validated values; constructors guard paging with ArgumentOutOfRangeException.
// Raw HTTP validation (400 VALIDATION_FAILED, error keys) belongs to the API step.
// Filter ids, when set, are well-formed (>= 1); ids that do not exist simply yield an empty page.

/// <summary>Filters combine with AND. IsActive null = both active and inactive. CategoryId matches the family's category exactly (no descendants).</summary>
public sealed record VariantListQuery
{
    public VariantListQuery(
        int page = PagingRules.DefaultPage,
        int pageSize = PagingRules.DefaultPageSize,
        VariantSort? sort = null,
        int? categoryId = null,
        int? brandId = null,
        int? productFamilyId = null,
        bool? isActive = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? VariantSort.Default;
        CategoryId = categoryId;
        BrandId = brandId;
        ProductFamilyId = productFamilyId;
        IsActive = isActive;
    }

    public int Page { get; }
    public int PageSize { get; }
    public VariantSort Sort { get; }
    public int? CategoryId { get; }
    public int? BrandId { get; }
    public int? ProductFamilyId { get; }
    public bool? IsActive { get; }

    public long Offset => PagingRules.GetOffset(Page, PageSize);
}

public sealed record CategoryListQuery
{
    public CategoryListQuery(int page = PagingRules.DefaultPage, int pageSize = PagingRules.DefaultPageSize, CategorySort? sort = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? CategorySort.Default;
    }

    public int Page { get; }
    public int PageSize { get; }
    public CategorySort Sort { get; }
    public long Offset => PagingRules.GetOffset(Page, PageSize);
}

public sealed record BrandListQuery
{
    public BrandListQuery(int page = PagingRules.DefaultPage, int pageSize = PagingRules.DefaultPageSize, BrandSort? sort = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? BrandSort.Default;
    }

    public int Page { get; }
    public int PageSize { get; }
    public BrandSort Sort { get; }
    public long Offset => PagingRules.GetOffset(Page, PageSize);
}

public sealed record UnitListQuery
{
    public UnitListQuery(int page = PagingRules.DefaultPage, int pageSize = PagingRules.DefaultPageSize, UnitSort? sort = null)
    {
        PagingRules.Validate(page, pageSize);
        Page = page;
        PageSize = pageSize;
        Sort = sort ?? UnitSort.Default;
    }

    public int Page { get; }
    public int PageSize { get; }
    public UnitSort Sort { get; }
    public long Offset => PagingRules.GetOffset(Page, PageSize);
}
