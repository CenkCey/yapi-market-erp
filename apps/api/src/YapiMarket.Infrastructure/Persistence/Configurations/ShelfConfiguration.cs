using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

internal sealed class ShelfConfiguration : IEntityTypeConfiguration<Shelf>
{
    public void Configure(EntityTypeBuilder<Shelf> b)
    {
        b.ToTable("Shelves");
        b.HasKey(x => x.Id);
        b.Property<byte[]>("RowVersion").IsRowVersion().IsRequired(); // ADR-047: ETag / If-Match token
        b.Property(x => x.Code).IsRequired().HasMaxLength(CatalogLimits.ShelfCodeMaxLength).UseCollation(Collations.CodeNeutral);
        b.Property(x => x.Name).IsRequired().HasMaxLength(CatalogLimits.ShelfNameMaxLength).UseCollation(Collations.TurkishName);
        b.Property(x => x.IsActive).IsRequired();
        b.HasIndex(x => x.Code).IsUnique().HasDatabaseName("IX_Shelves_Code");
    }
}

internal sealed class VariantShelfAssignmentConfiguration : IEntityTypeConfiguration<VariantShelfAssignment>
{
    public void Configure(EntityTypeBuilder<VariantShelfAssignment> b)
    {
        b.ToTable("VariantShelfAssignments", t => t.HasCheckConstraint("CK_VariantShelfAssignments_Period", "[EndedAt] IS NULL OR [EndedAt] >= [AssignedAt]"));
        b.HasKey(x => x.Id);
        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne(x => x.Shelf).WithMany().HasForeignKey(x => x.ShelfId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        // At most ONE open (current) assignment per variant; the shelf index serves the deactivation check.
        b.HasIndex(x => x.VariantId).IsUnique().HasFilter("[EndedAt] IS NULL").HasDatabaseName("UX_VariantShelfAssignments_Current");
        b.HasIndex(x => x.ShelfId).HasFilter("[EndedAt] IS NULL").HasDatabaseName("IX_VariantShelfAssignments_ShelfId_Current");
        b.HasIndex(x => new { x.VariantId, x.AssignedAt }).HasDatabaseName("IX_VariantShelfAssignments_VariantId_AssignedAt");
    }
}
