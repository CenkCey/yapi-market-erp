namespace YapiMarket.Application.Catalog;

public enum SortDirection
{
    Ascending = 0,
    Descending = 1,
}

// Contract wire values are the camelCase field name, optionally prefixed with '-' for descending (parsed in the API step).
// A stable tiebreaker on the resource id, ascending, is ALWAYS applied last by the implementation so paging is deterministic.
// When the requested field is the id itself, the requested direction applies and no extra key is needed.

public enum VariantSortField
{
    VariantId = 0,
    Sku = 1,
    ProductFamilyName = 2,
    SalesPrice = 3,
}

public enum CategorySortField
{
    Name = 0,
    CategoryId = 1,
}

public enum BrandSortField
{
    Name = 0,
    BrandId = 1,
}

public enum UnitSortField
{
    Code = 0,
    Name = 1,
    UnitId = 2,
}

/// <summary>Default: variantId ascending. Tiebreaker: VariantId ascending.</summary>
public readonly record struct VariantSort(VariantSortField Field, SortDirection Direction)
{
    public static VariantSort Default => new(VariantSortField.VariantId, SortDirection.Ascending);
}

/// <summary>Default: name ascending. Tiebreaker: CategoryId ascending.</summary>
public readonly record struct CategorySort(CategorySortField Field, SortDirection Direction)
{
    public static CategorySort Default => new(CategorySortField.Name, SortDirection.Ascending);
}

/// <summary>Default: name ascending. Tiebreaker: BrandId ascending.</summary>
public readonly record struct BrandSort(BrandSortField Field, SortDirection Direction)
{
    public static BrandSort Default => new(BrandSortField.Name, SortDirection.Ascending);
}

/// <summary>Default: code ascending. Tiebreaker: UnitId ascending.</summary>
public readonly record struct UnitSort(UnitSortField Field, SortDirection Direction)
{
    public static UnitSort Default => new(UnitSortField.Code, SortDirection.Ascending);
}
