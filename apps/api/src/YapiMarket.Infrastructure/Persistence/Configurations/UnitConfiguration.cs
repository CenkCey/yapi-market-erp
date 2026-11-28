using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

internal sealed class UnitConfiguration : IEntityTypeConfiguration<Unit>
{
    public void Configure(EntityTypeBuilder<Unit> b)
    {
        b.ToTable("Units");
        b.HasKey(x => x.Id);
        b.Property(x => x.Code).IsRequired().HasMaxLength(CatalogLimits.UnitCodeMaxLength)
            .IsUnicode(true).UseCollation(Collations.CodeNeutral);
        b.Property(x => x.Name).IsRequired().HasMaxLength(CatalogLimits.UnitNameMaxLength)
            .UseCollation(Collations.TurkishName);
        // ADR-039 D1: false (default) = integral stock quantities only. Additive column, default 0 for existing rows.
        b.Property(x => x.AllowsFractionalQuantity).IsRequired().HasDefaultValue(false);
        b.HasIndex(x => x.Code).IsUnique();
    }
}
