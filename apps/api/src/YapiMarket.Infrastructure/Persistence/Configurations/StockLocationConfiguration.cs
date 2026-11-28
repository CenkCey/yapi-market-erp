using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// Seeded stock location reference data (ADR-039 D3). The key is the stored tinyint <c>LocationId</c> (see <see cref="StockLocationIds"/>);
/// the Domain enum numerics are not persisted. <c>Code</c> holds the stable wire code.
/// </summary>
internal sealed class StockLocationConfiguration : IEntityTypeConfiguration<StockLocation>
{
    public void Configure(EntityTypeBuilder<StockLocation> b)
    {
        b.ToTable("StockLocations", t =>
        {
            t.HasCheckConstraint("CK_StockLocations_Kind", "[Kind] IN ('Physical', 'VirtualWithBalance', 'VirtualWithoutBalance')");
        });
        b.HasKey(x => x.Code);
        b.Property(x => x.Code).HasColumnName("LocationId").HasConversion(StockConversions.LocationConverter).ValueGeneratedNever();
        b.Property(x => x.WireCode).HasColumnName("Code").IsRequired().HasMaxLength(32).IsUnicode(false);
        b.Property(x => x.Kind).HasConversion(StockConversions.LocationKindConverter).IsRequired().HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.HasBalance).IsRequired();
        b.Property(x => x.CanHoldReserved).IsRequired();
        b.HasIndex(x => x.WireCode).IsUnique().HasDatabaseName("UX_StockLocations_Code");
        b.HasData(StockLocations.All);
    }
}
