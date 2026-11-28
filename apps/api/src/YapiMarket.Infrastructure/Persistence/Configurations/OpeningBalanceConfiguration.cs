using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// Opening-stock document (ADR-020/041). The rowversion is the ETag source (ADR-011). Because replacing the lines changes only child
/// rows, the domain bumps <c>Revision</c> on every change, so the document row itself is updated and its rowversion (hence the ETag) changes.
/// </summary>
internal sealed class OpeningBalanceConfiguration : IEntityTypeConfiguration<OpeningBalance>
{
    public void Configure(EntityTypeBuilder<OpeningBalance> b)
    {
        var draft = OpeningBalanceStatuses.ToWire(OpeningBalanceStatus.Draft);
        var posted = OpeningBalanceStatuses.ToWire(OpeningBalanceStatus.Posted);
        var cancelled = OpeningBalanceStatuses.ToWire(OpeningBalanceStatus.Cancelled);

        b.ToTable("OpeningBalances", t =>
        {
            t.HasCheckConstraint("CK_OpeningBalances_Status", $"[Status] IN ('{draft}', '{posted}', '{cancelled}')");
            t.HasCheckConstraint("CK_OpeningBalances_Revision_Positive", "[Revision] >= 1");
            t.HasCheckConstraint(
                "CK_OpeningBalances_Status_Audit_Consistent",
                $"([Status] = '{draft}' AND [PostedAt] IS NULL AND [PostedByUserId] IS NULL AND [CancelledAt] IS NULL AND [CancelledByUserId] IS NULL) " +
                $"OR ([Status] = '{posted}' AND [PostedAt] IS NOT NULL AND [PostedByUserId] IS NOT NULL AND [CancelledAt] IS NULL AND [CancelledByUserId] IS NULL) " +
                $"OR ([Status] = '{cancelled}' AND [CancelledAt] IS NOT NULL AND [CancelledByUserId] IS NOT NULL AND [PostedAt] IS NULL AND [PostedByUserId] IS NULL)");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("OpeningBalanceId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.Status).HasConversion(StockConversions.OpeningStatusConverter).IsRequired().HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.Revision).IsRequired();
        b.Property(x => x.RowVersion).IsRowVersion();
        b.Property(x => x.CreatedAt).IsRequired();
        b.Property(x => x.PostedAt);
        b.Property(x => x.CancelledAt);

        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.PostedByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CancelledByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        b.HasMany(x => x.Lines).WithOne().HasForeignKey("OpeningBalanceId").IsRequired().OnDelete(DeleteBehavior.Cascade);
        b.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);

        b.HasIndex(x => new { x.CreatedAt, x.Id }).HasDatabaseName("IX_OpeningBalances_CreatedAt_OpeningBalanceId");
        b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("IX_OpeningBalances_Status_CreatedAt");
        b.HasIndex(x => x.CreatedByUserId).HasDatabaseName("IX_OpeningBalances_CreatedByUserId");
        b.HasIndex(x => x.PostedByUserId).HasFilter("[PostedByUserId] IS NOT NULL").HasDatabaseName("IX_OpeningBalances_PostedByUserId");
        b.HasIndex(x => x.CancelledByUserId).HasFilter("[CancelledByUserId] IS NOT NULL").HasDatabaseName("IX_OpeningBalances_CancelledByUserId");
    }
}

internal sealed class OpeningBalanceLineConfiguration : IEntityTypeConfiguration<OpeningBalanceLine>
{
    public void Configure(EntityTypeBuilder<OpeningBalanceLine> b)
    {
        var targets = StockLocationIds.IdList(l => StockLocations.IsOpeningTarget(l.Code));
        b.ToTable("OpeningBalanceLines", t =>
        {
            t.HasCheckConstraint("CK_OpeningBalanceLines_Quantity_Positive", "[Quantity] > 0");
            t.HasCheckConstraint("CK_OpeningBalanceLines_Location", $"[LocationId] IN ({targets})");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("LineId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.VariantId).IsRequired();
        b.Property(x => x.Location).HasColumnName("LocationId").HasConversion(StockConversions.LocationConverter).IsRequired();
        b.Property(x => x.Quantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();

        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StockLocation>().WithMany().HasForeignKey(x => x.Location).IsRequired().OnDelete(DeleteBehavior.Restrict);

        // Backstop of the domain's "same variant x location once per document" rule (EF orders deletes before inserts for unique values).
        b.HasIndex("OpeningBalanceId", nameof(OpeningBalanceLine.VariantId), nameof(OpeningBalanceLine.Location))
            .IsUnique().HasDatabaseName("UX_OpeningBalanceLines_Document_Variant_Location");
        b.HasIndex(x => x.VariantId).HasDatabaseName("IX_OpeningBalanceLines_VariantId");
        b.HasIndex(x => x.Location).HasDatabaseName("IX_OpeningBalanceLines_LocationId");
    }
}
