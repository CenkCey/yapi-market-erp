using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

internal sealed class BrandConfiguration : IEntityTypeConfiguration<Brand>
{
    public void Configure(EntityTypeBuilder<Brand> b)
    {
        b.ToTable("Brands");
        b.HasKey(x => x.Id);
        b.Property<byte[]>("RowVersion").IsRowVersion().IsRequired(); // ADR-047: ETag / If-Match token (shadow, domain stays persistence-free)
        b.Property(x => x.Name).IsRequired().HasMaxLength(CatalogLimits.BrandNameMaxLength)
            .UseCollation(Collations.TurkishName);
        b.HasIndex(x => x.Name).IsUnique().HasDatabaseName("IX_Brands_Name");
    }
}
