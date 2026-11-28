using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

internal sealed class CategoryConfiguration : IEntityTypeConfiguration<Category>
{
    public void Configure(EntityTypeBuilder<Category> b)
    {
        b.ToTable("Categories");
        b.HasKey(x => x.Id);
        b.Property<byte[]>("RowVersion").IsRowVersion().IsRequired(); // ADR-047: ETag / If-Match token
        b.Property(x => x.Name).IsRequired().HasMaxLength(CatalogLimits.CategoryNameMaxLength)
            .UseCollation(Collations.TurkishName);
        b.HasIndex(x => x.Name).IsUnique().HasDatabaseName("IX_Categories_Name");
    }
}
