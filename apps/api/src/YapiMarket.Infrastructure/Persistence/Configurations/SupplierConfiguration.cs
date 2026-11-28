using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

internal sealed class SupplierConfiguration : IEntityTypeConfiguration<Supplier>
{
    public void Configure(EntityTypeBuilder<Supplier> b)
    {
        b.ToTable("Suppliers");
        b.HasKey(x => x.Id);
        b.Property<byte[]>("RowVersion").IsRowVersion().IsRequired(); // ADR-047: ETag / If-Match token
        b.Property(x => x.Code).IsRequired().HasMaxLength(CatalogLimits.SupplierCodeMaxLength).UseCollation(Collations.CodeNeutral);
        b.Property(x => x.Name).IsRequired().HasMaxLength(CatalogLimits.SupplierNameMaxLength).UseCollation(Collations.TurkishName);
        b.Property(x => x.ContactName).HasMaxLength(CatalogLimits.SupplierContactNameMaxLength).UseCollation(Collations.TurkishName);
        b.Property(x => x.Phone).HasMaxLength(CatalogLimits.SupplierPhoneMaxLength);
        b.Property(x => x.Email).HasMaxLength(CatalogLimits.SupplierEmailMaxLength);
        b.Property(x => x.Address).HasMaxLength(CatalogLimits.SupplierAddressMaxLength).UseCollation(Collations.TurkishName);
        b.Property(x => x.IsActive).IsRequired();
        b.HasIndex(x => x.Code).IsUnique().HasDatabaseName("IX_Suppliers_Code");
    }
}

internal sealed class VariantSupplierConfiguration : IEntityTypeConfiguration<VariantSupplier>
{
    public void Configure(EntityTypeBuilder<VariantSupplier> b)
    {
        b.ToTable("VariantSuppliers");
        b.HasKey(x => new { x.VariantId, x.SupplierId });
        b.Property(x => x.IsDefault).IsRequired();
        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Supplier>().WithMany().HasForeignKey(x => x.SupplierId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        // ADR-050 P5: at most ONE default supplier per variant.
        b.HasIndex(x => x.VariantId).IsUnique().HasFilter("[IsDefault] = 1").HasDatabaseName("UX_VariantSuppliers_Default");
        b.HasIndex(x => x.SupplierId).HasDatabaseName("IX_VariantSuppliers_SupplierId");
    }
}
