namespace YapiMarket.Domain.Catalog;

/// <summary>Flat product category (no hierarchy, no active flag).</summary>
public class Category
{
    private Category() { } // EF Core

    public Category(string name)
    {
        Name = Guard.RequiredText(name, CatalogLimits.CategoryNameMaxLength, nameof(name));
    }

    public int Id { get; private set; }
    public string Name { get; private set; } = null!;

    public void Rename(string name) => Name = Guard.RequiredText(name, CatalogLimits.CategoryNameMaxLength, nameof(name));
}
