using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// Stock count document (ADR-024, ADR-048 D3/D9). Exists from submission: SUBMITTED, then once APPROVED, REJECTED or CANCELLED. The domain bumps <c>Revision</c>
/// on close so the header row (hence its rowversion, the ETag source, ADR-011) changes. Lines are immutable except <c>IsOpen</c> (set to 0 on close).
/// </summary>
internal sealed class StockCountConfiguration : IEntityTypeConfiguration<StockCount>
{
    public const string OpenLineIndex = "UX_StockCountLines_Open_Variant_Location";

    public void Configure(EntityTypeBuilder<StockCount> b)
    {
        var submitted = StockCountStatuses.ToWire(StockCountStatus.Submitted);
        var statuses = string.Join(", ", Enum.GetValues<StockCountStatus>().Select(s => $"'{StockCountStatuses.ToWire(s)}'"));

        b.ToTable("StockCounts", t =>
        {
            t.HasCheckConstraint("CK_StockCounts_Status", $"[Status] IN ({statuses})");
            t.HasCheckConstraint("CK_StockCounts_Revision_Positive", "[Revision] >= 1");
            t.HasCheckConstraint("CK_StockCounts_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
            t.HasCheckConstraint("CK_StockCounts_ClosedAt_Utc", "[ClosedAt] IS NULL OR DATEPART(TZoffset, [ClosedAt]) = 0");
            // Open (SUBMITTED) has no close audit; every closed state has both closer and time, and time does not precede creation.
            t.HasCheckConstraint(
                "CK_StockCounts_Status_Audit_Consistent",
                $"([Status] = '{submitted}' AND [ClosedAt] IS NULL AND [ClosedByUserId] IS NULL) " +
                $"OR ([Status] <> '{submitted}' AND [ClosedAt] IS NOT NULL AND [ClosedByUserId] IS NOT NULL AND [ClosedAt] >= [CreatedAt])");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("StockCountId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.Status).HasConversion(StockConversions.StockCountStatusConverter).IsRequired().HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.Revision).IsRequired();
        b.Property(x => x.RowVersion).IsRowVersion();
        b.Property(x => x.CreatedAt).IsRequired();
        b.Property(x => x.ClosedAt);

        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CreatedByUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ClosedByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        b.HasMany(x => x.Lines).WithOne().HasForeignKey("StockCountId").IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);

        b.HasIndex(x => new { x.CreatedAt, x.Id }).HasDatabaseName("IX_StockCounts_CreatedAt_StockCountId");
        b.HasIndex(x => new { x.Status, x.CreatedAt }).HasDatabaseName("IX_StockCounts_Status_CreatedAt");
        b.HasIndex(x => x.CreatedByUserId).HasDatabaseName("IX_StockCounts_CreatedByUserId");
        b.HasIndex(x => x.ClosedByUserId).HasFilter("[ClosedByUserId] IS NOT NULL").HasDatabaseName("IX_StockCounts_ClosedByUserId");
    }
}

internal sealed class StockCountLineConfiguration : IEntityTypeConfiguration<StockCountLine>
{
    public void Configure(EntityTypeBuilder<StockCountLine> b)
    {
        var targets = StockLocationIds.IdList(l => StockLocations.IsOpeningTarget(l.Code)); // countable: SHELF_AREA, WAREHOUSE
        var reasons = string.Join(", ", Enum.GetValues<StockCountReason>().Select(r => $"'{StockCountReasons.ToWire(r)}'"));
        var other = StockCountReasons.ToWire(StockCountReason.Other);

        b.ToTable("StockCountLines", t =>
        {
            t.HasCheckConstraint("CK_StockCountLines_Location", $"[LocationId] IN ({targets})");
            t.HasCheckConstraint("CK_StockCountLines_SystemQuantity_Range", "[SystemQuantity] >= 0");
            t.HasCheckConstraint("CK_StockCountLines_CountedQuantity_Range", "[CountedQuantity] >= 0 AND [CountedQuantity] <= 999999999.999");
            t.HasCheckConstraint("CK_StockCountLines_Reason", $"[Reason] IN ({reasons})");
            t.HasCheckConstraint("CK_StockCountLines_Note_Length", $"[Note] IS NULL OR LEN([Note]) BETWEEN 1 AND {StockLimits.MaxCountNoteLength}");
            t.HasCheckConstraint("CK_StockCountLines_Note_Required_For_Other", $"[Reason] <> '{other}' OR [Note] IS NOT NULL");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("LineId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.VariantId).IsRequired();
        b.Property(x => x.Location).HasColumnName("LocationId").HasConversion(StockConversions.LocationConverter).IsRequired();
        b.Property(x => x.SystemQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.CountedQuantity).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.Reason).HasConversion(StockConversions.StockCountReasonConverter).IsRequired().HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.Note).HasMaxLength(StockLimits.MaxCountNoteLength); // nvarchar: free user text
        b.Property(x => x.IsOpen).IsRequired();

        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StockLocation>().WithMany().HasForeignKey(x => x.Location).IsRequired().OnDelete(DeleteBehavior.Restrict);

        // ADR-048 D3/D9: one open count line per variant x location. Last line of defence behind the WAREHOUSE-lock protocol (409 COUNT_PENDING).
        b.HasIndex(x => new { x.VariantId, x.Location }).IsUnique().HasFilter("[IsOpen] = 1").HasDatabaseName(StockCountConfiguration.OpenLineIndex);
        b.HasIndex("StockCountId").HasDatabaseName("IX_StockCountLines_StockCountId");
        b.HasIndex(x => x.VariantId).HasDatabaseName("IX_StockCountLines_VariantId");
        b.HasIndex(x => x.Location).HasDatabaseName("IX_StockCountLines_LocationId");
    }
}
