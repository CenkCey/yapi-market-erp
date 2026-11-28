using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

public sealed class ProductVariantConfiguration : IEntityTypeConfiguration<ProductVariant>
{
    public const string VariantIdSequence = "VariantIdSequence";
    public const int VariantIdSequenceStart = 10001;

    public void Configure(EntityTypeBuilder<ProductVariant> b)
    {
        b.ToTable("ProductVariants", t =>
        {
            t.HasCheckConstraint("CK_ProductVariants_SalesPrice_NonNegative", "[SalesPrice] >= 0");
            t.HasCheckConstraint("CK_ProductVariants_StockPolicy_NonNegative",
                "([ShelfMinimum] IS NULL OR [ShelfMinimum] >= 0) AND ([WarehouseMinimum] IS NULL OR [WarehouseMinimum] >= 0) AND ([TargetStock] IS NULL OR [TargetStock] >= 0)");
            t.HasCheckConstraint("CK_ProductVariants_ShelfRequestQuantity_Positive", "[ShelfRequestQuantity] IS NULL OR [ShelfRequestQuantity] > 0");
        });
        b.HasKey(x => x.Id);

        // VariantId (ADR-014/037): value comes from a SQL Server SEQUENCE AS int, NO CACHE (no gaps after
        // restart; ids are hand-typed). Deliberately NOT an identity column: the default constraint draws
        // from the sequence when EF omits the column on INSERT and reads the value back.
        b.Property(x => x.Id)
            .HasColumnName("VariantId")
            .HasDefaultValueSql($"NEXT VALUE FOR [dbo].[{VariantIdSequence}]")
            .ValueGeneratedOnAdd();

        b.Property(x => x.Sku).IsRequired().HasMaxLength(CatalogLimits.SkuMaxLength)
            .UseCollation(Collations.CodeNeutral);
        b.Property(x => x.SalesPrice).HasPrecision(CatalogLimits.MoneyPrecision, CatalogLimits.MoneyScale);
        b.Property(x => x.IsActive).IsRequired();
        // ADR-047 S5 stock policy (A5: null = unset); decimal(18,3) like every quantity.
        b.Property(x => x.ShelfMinimum).HasPrecision(18, 3);
        b.Property(x => x.ShelfRequestQuantity).HasPrecision(18, 3);
        b.Property(x => x.WarehouseMinimum).HasPrecision(18, 3);
        b.Property(x => x.TargetStock).HasPrecision(18, 3);
        // ADR-047 A3: shadow rowversion = the variant-wide ETag; child writes bump it with a no-op UPDATE under the variant lock.
        b.Property<byte[]>("RowVersion").IsRowVersion().IsRequired();

        b.HasOne(x => x.ProductFamily).WithMany().HasForeignKey(x => x.ProductFamilyId)
            .IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne(x => x.Unit).WithMany().HasForeignKey(x => x.UnitId)
            .IsRequired().OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => x.Sku).IsUnique().HasDatabaseName("IX_ProductVariants_Sku");
        b.HasIndex(x => x.ProductFamilyId);
        b.HasIndex(x => x.UnitId);
        b.HasIndex(x => x.IsActive);
        b.HasIndex(x => x.SalesPrice);
    }
}
