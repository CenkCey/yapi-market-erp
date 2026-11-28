namespace YapiMarket.Domain.Catalog;

public class Brand
{
    private Brand() { } // EF Core

    public Brand(string name)
    {
        Name = Guard.RequiredText(name, CatalogLimits.BrandNameMaxLength, nameof(name));
    }

    public int Id { get; private set; }
    public string Name { get; private set; } = null!;

    public void Rename(string name) => Name = Guard.RequiredText(name, CatalogLimits.BrandNameMaxLength, nameof(name));
}
