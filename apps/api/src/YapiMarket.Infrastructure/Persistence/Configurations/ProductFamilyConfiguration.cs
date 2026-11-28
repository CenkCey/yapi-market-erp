using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

internal sealed class ProductFamilyConfiguration : IEntityTypeConfiguration<ProductFamily>
{
    public void Configure(EntityTypeBuilder<ProductFamily> b)
    {
        b.ToTable("ProductFamilies");
        b.HasKey(x => x.Id);
        b.Property<byte[]>("RowVersion").IsRowVersion().IsRequired(); // ADR-047: ETag / If-Match token (shadow, domain stays persistence-free)
        b.Property(x => x.Name).IsRequired().HasMaxLength(CatalogLimits.ProductFamilyNameMaxLength)
            .UseCollation(Collations.TurkishName);

        b.HasOne(x => x.Category).WithMany().HasForeignKey(x => x.CategoryId)
            .IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne(x => x.Brand).WithMany().HasForeignKey(x => x.BrandId)
            .IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        // Filters (categoryId, brandId) and name sort. Index names are EF defaults (IX_ProductFamilies_*).
        b.HasIndex(x => x.CategoryId);
        b.HasIndex(x => x.BrandId);
        b.HasIndex(x => x.Name);
    }
}
