namespace YapiMarket.Domain.Catalog;

/// <summary>
/// A supplier (ADR-050 S1): firm and contact data. The code is unique. A supplier is never deleted; it is deactivated (no reactivation in S1).
/// Contact members are optional (null when blank).
/// </summary>
public class Supplier
{
    private Supplier() { } // EF Core

    public Supplier(string code, string name, string? contactName, string? phone, string? email, string? address)
    {
        Apply(code, name, contactName, phone, email, address);
        IsActive = true;
    }

    public int Id { get; private set; }
    public string Code { get; private set; } = null!;
    public string Name { get; private set; } = null!;
    public string? ContactName { get; private set; }
    public string? Phone { get; private set; }
    public string? Email { get; private set; }
    public string? Address { get; private set; }
    public bool IsActive { get; private set; }

    /// <summary>Full replacement of every editable member.</summary>
    public void Update(string code, string name, string? contactName, string? phone, string? email, string? address) =>
        Apply(code, name, contactName, phone, email, address);

    public void Deactivate() => IsActive = false;

    private void Apply(string code, string name, string? contactName, string? phone, string? email, string? address)
    {
        Code = Guard.RequiredText(code, CatalogLimits.SupplierCodeMaxLength, nameof(code));
        Name = Guard.RequiredText(name, CatalogLimits.SupplierNameMaxLength, nameof(name));
        ContactName = Guard.OptionalText(contactName, CatalogLimits.SupplierContactNameMaxLength, nameof(contactName));
        Phone = Guard.OptionalText(phone, CatalogLimits.SupplierPhoneMaxLength, nameof(phone));
        Email = Guard.OptionalText(email, CatalogLimits.SupplierEmailMaxLength, nameof(email));
        Address = Guard.OptionalText(address, CatalogLimits.SupplierAddressMaxLength, nameof(address));
    }
}

/// <summary>Mapping variant to supplier (ADR-050 P5). At most one row per variant has <see cref="IsDefault"/> (filtered unique index); the default only preselects.</summary>
public class VariantSupplier
{
    private VariantSupplier() { } // EF Core

    public VariantSupplier(int variantId, int supplierId, bool isDefault)
    {
        VariantId = Guard.PositiveId(variantId, nameof(variantId));
        SupplierId = Guard.PositiveId(supplierId, nameof(supplierId));
        IsDefault = isDefault;
    }

    public int VariantId { get; private set; }
    public int SupplierId { get; private set; }
    public bool IsDefault { get; private set; }
}
