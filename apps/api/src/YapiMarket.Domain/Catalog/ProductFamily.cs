namespace YapiMarket.Domain.Catalog;

/// <summary>Parent product (ana urun). Holds no stock itself. Brand is optional (ADR-037).</summary>
public class ProductFamily
{
    private ProductFamily() { } // EF Core

    public ProductFamily(string name, int categoryId, int? brandId = null)
    {
        Name = Guard.RequiredText(name, CatalogLimits.ProductFamilyNameMaxLength, nameof(name));
        CategoryId = Guard.PositiveId(categoryId, nameof(categoryId));
        BrandId = brandId is null ? null : Guard.PositiveId(brandId.Value, nameof(brandId));
    }

    public int Id { get; private set; }
    public string Name { get; private set; } = null!;
    public int CategoryId { get; private set; }
    public int? BrandId { get; private set; }

    public Category Category { get; private set; } = null!;
    public Brand? Brand { get; private set; }

    /// <summary>Full replacement of name, category and brand (ADR-047).</summary>
    public void Update(string name, int categoryId, int? brandId)
    {
        Name = Guard.RequiredText(name, CatalogLimits.ProductFamilyNameMaxLength, nameof(name));
        CategoryId = Guard.PositiveId(categoryId, nameof(categoryId));
        BrandId = brandId is null ? null : Guard.PositiveId(brandId.Value, nameof(brandId));
    }
}
