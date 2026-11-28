using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// Simulated sale (ADR-023, ADR-048 D2/D9). Exists only as COMPLETED, then once CANCELLED. The domain bumps <c>Revision</c> on cancel so the
/// header row (hence its rowversion, the ETag source, ADR-011) changes. Lines are immutable (the grants give no UPDATE/DELETE on them).
/// </summary>
internal sealed class SaleConfiguration : IEntityTypeConfiguration<Sale>
{
    public void Configure(EntityTypeBuilder<Sale> b)
    {
        var completed = SaleStatuses.ToWire(SaleStatus.Completed);
        var cancelled = SaleStatuses.ToWire(SaleStatus.Cancelled);

        b.ToTable("Sales", t =>
        {
            t.HasCheckConstraint("CK_Sales_Status", $"[Status] IN ('{completed}', '{cancelled}')");
            t.HasCheckConstraint("CK_Sales_Revision_Positive", "[Revision] >= 1");
            t.HasCheckConstraint("CK_Sales_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
            t.HasCheckConstraint("CK_Sales_CancelledAt_Utc", "[CancelledAt] IS NULL OR DATEPART(TZoffset, [CancelledAt]) = 0");
            t.HasCheckConstraint(
                "CK_Sales_Status_Audit_Consistent",
                $"([Status] = '{completed}' AND [CancelledAt] IS NULL AND [CancelledByUserId] IS NULL AND [CancelReason] IS NULL) " +
                $"OR ([Status] = '{cancelled}' AND [CancelledAt] IS NOT NULL AND [CancelledByUserId] IS NOT NULL AND [CancelReason] IS NOT NULL " +
                $"AND LEN([CancelReason]) BETWEEN 1 AND {StockLimits.MaxCancelReasonLength} AND [CancelledAt] >= [CreatedAt])");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("SaleId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.Status).HasConversion(StockConversions.SaleStatusConverter).IsRequired().HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.Revision).IsRequired();
        b.Property(x => x.RowVersion).IsRowVersion();
        b.Property(x => x.CreatedAt).IsRequired();
        b.Property(x => x.CancelledAt);
        b.Property(x => x.CancelReason).HasMaxLength(StockLimits.MaxCancelReasonLength); // nvarchar: free user text

        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CancelledByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        b.HasMany(x => x.Lines).WithOne().HasForeignKey("SaleId").IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);

        b.HasIndex(x => new { x.CreatedAt, x.Id }).HasDatabaseName("IX_Sales_CreatedAt_SaleId");
        b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("IX_Sales_Status_CreatedAt");
        b.HasIndex(x => x.CreatedByUserId).HasDatabaseName("IX_Sales_CreatedByUserId");
        b.HasIndex(x => x.CancelledByUserId).HasFilter("[CancelledByUserId] IS NOT NULL").HasDatabaseName("IX_Sales_CancelledByUserId");
    }
}

internal sealed class SaleLineConfiguration : IEntityTypeConfiguration<SaleLine>
{
    public void Configure(EntityTypeBuilder<SaleLine> b)
    {
        b.ToTable("SaleLines", t =>
        {
            t.HasCheckConstraint("CK_SaleLines_Quantity_Range", "[Quantity] > 0 AND [Quantity] <= 999999999.999");
            t.HasCheckConstraint("CK_SaleLines_UnitPrice_NonNegative", "[UnitPrice] >= 0");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("LineId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.VariantId).IsRequired();
        b.Property(x => x.Quantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.UnitPrice).HasColumnType("decimal(18,2)").IsRequired();

        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);

        b.HasIndex("SaleId", nameof(SaleLine.VariantId)).IsUnique().HasDatabaseName("UX_SaleLines_Sale_Variant");
        b.HasIndex(x => x.VariantId).HasDatabaseName("IX_SaleLines_VariantId");
    }
}
