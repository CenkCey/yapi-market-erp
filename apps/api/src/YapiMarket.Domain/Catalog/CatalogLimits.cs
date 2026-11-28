namespace YapiMarket.Domain.Catalog;

/// <summary>
/// Single source of truth for catalog string lengths and money bounds (ADR-037, contract openapi.yaml).
/// The database mapping must use these constants.
/// </summary>
public static class CatalogLimits
{
    public const int SkuMaxLength = 64;
    public const int ProductFamilyNameMaxLength = 200;
    public const int BrandNameMaxLength = 100;
    public const int CategoryNameMaxLength = 100;
    public const int AttributeKeyMaxLength = 50;
    public const int AttributeNameMaxLength = 100;
    public const int AttributeOptionValueMaxLength = 100;
    public const int MaxAttributeOptions = 200;
    public const int AttributeTextValueMaxLength = 200;
    public const int MaxVariantAttributeValues = 100;
    public const int AttributeNumberPrecision = 18;
    public const int AttributeNumberScale = 6;
    public const int ShelfCodeMaxLength = 32;
    public const int ShelfNameMaxLength = 100;
    public const int SupplierCodeMaxLength = 32;
    public const int SupplierNameMaxLength = 200;
    public const int SupplierContactNameMaxLength = 100;
    public const int SupplierPhoneMaxLength = 50;
    public const int SupplierEmailMaxLength = 254;
    public const int SupplierAddressMaxLength = 500;
    public const int MaxVariantSuppliers = 50;
    public const int UnitCodeMaxLength = 16;
    public const int UnitNameMaxLength = 50;

    /// <summary>Money columns are decimal(18,2).</summary>
    public const int MoneyPrecision = 18;
    public const int MoneyScale = 2;

    /// <summary>Largest representable amount: 16 integer digits and 2 fractional digits.</summary>
    public const decimal MoneyMaxValue = 9999999999999999.99m;
}
