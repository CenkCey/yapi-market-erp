namespace YapiMarket.Domain.Catalog;

/// <summary>Unit of measure of a variant.</summary>
public class Unit
{
    private Unit() { } // EF Core

    public Unit(string code, string name, bool allowsFractionalQuantity = false)
    {
        Code = Guard.RequiredText(code, CatalogLimits.UnitCodeMaxLength, nameof(code));
        Name = Guard.RequiredText(name, CatalogLimits.UnitNameMaxLength, nameof(name));
        AllowsFractionalQuantity = allowsFractionalQuantity;
    }

    public int Id { get; private set; }
    public string Code { get; private set; } = null!;
    public string Name { get; private set; } = null!;

    /// <summary>
    /// ADR-039 D1: false (default) = stock quantities of variants in this unit must be integral; true = up to three decimals.
    /// Persisting this column needs an additive migration (S2).
    /// </summary>
    public bool AllowsFractionalQuantity { get; private set; }
}
