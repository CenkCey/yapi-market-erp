using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

internal sealed class AttributeDefinitionConfiguration : IEntityTypeConfiguration<AttributeDefinition>
{
    public void Configure(EntityTypeBuilder<AttributeDefinition> b)
    {
        b.ToTable("AttributeDefinitions");
        b.HasKey(x => x.Id);
        b.Property<byte[]>("RowVersion").IsRowVersion().IsRequired(); // ADR-047: ETag also covers the options
        b.Property(x => x.Key).IsRequired().HasMaxLength(CatalogLimits.AttributeKeyMaxLength);
        b.Property(x => x.Name).IsRequired().HasMaxLength(CatalogLimits.AttributeNameMaxLength).UseCollation(Collations.TurkishName);
        b.Property(x => x.Type).HasConversion<byte>();
        b.HasOne<Category>().WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.NoAction);
        b.HasIndex(x => new { x.CategoryId, x.Key }).IsUnique().HasDatabaseName("IX_AttributeDefinitions_CategoryId_Key");
        b.HasMany(x => x.Options).WithOne().HasForeignKey(o => o.AttributeDefinitionId).OnDelete(DeleteBehavior.Cascade);
        b.Navigation(x => x.Options).HasField("_options").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class AttributeOptionConfiguration : IEntityTypeConfiguration<AttributeOption>
{
    public void Configure(EntityTypeBuilder<AttributeOption> b)
    {
        b.ToTable("AttributeOptions");
        b.HasKey(x => x.Id);
        b.Property(x => x.Value).IsRequired().HasMaxLength(CatalogLimits.AttributeOptionValueMaxLength).UseCollation(Collations.TurkishName);
    }
}

internal sealed class VariantAttributeValueConfiguration : IEntityTypeConfiguration<VariantAttributeValue>
{
    public void Configure(EntityTypeBuilder<VariantAttributeValue> b)
    {
        b.ToTable("VariantAttributeValues", t => t.HasCheckConstraint("CK_VariantAttributeValues_OneValue",
            "([OptionId] IS NOT NULL AND [Value] IS NULL) OR ([OptionId] IS NULL AND [Value] IS NOT NULL)"));
        b.HasKey(x => new { x.VariantId, x.AttributeDefinitionId }).HasName("PK_VariantAttributeValues");
        b.Property(x => x.Value).HasMaxLength(CatalogLimits.AttributeTextValueMaxLength);
        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).OnDelete(DeleteBehavior.NoAction);
        b.HasOne<AttributeDefinition>().WithMany().HasForeignKey(x => x.AttributeDefinitionId).OnDelete(DeleteBehavior.NoAction);
        b.HasOne<AttributeOption>().WithMany().HasForeignKey(x => x.OptionId).OnDelete(DeleteBehavior.NoAction);
        b.HasIndex(x => x.AttributeDefinitionId).HasDatabaseName("IX_VariantAttributeValues_AttributeDefinitionId");
        b.HasIndex(x => x.OptionId).HasDatabaseName("IX_VariantAttributeValues_OptionId");
    }
}
