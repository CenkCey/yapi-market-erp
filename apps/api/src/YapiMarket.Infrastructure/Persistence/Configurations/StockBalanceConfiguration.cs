using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// One row per variant x balance-holding location (ADR-039 D4), created eagerly with the variant. OnHand/Reserved are changed ONLY by
/// <c>StockLedger</c> through conditional UPDATEs. The CHECK constraints are the last line of defence for the I3 invariants.
/// </summary>
internal sealed class StockBalanceConfiguration : IEntityTypeConfiguration<StockBalance>
{
    public void Configure(EntityTypeBuilder<StockBalance> b)
    {
        var reservedZeroIds = StockLocationIds.IdList(l => l.HasBalance && !l.CanHoldReserved);
        var balanceIds = StockLocationIds.IdList(l => l.HasBalance);

        b.ToTable("StockBalances", t =>
        {
            t.HasCheckConstraint("CK_StockBalances_OnHand_NonNegative", "[OnHand] >= 0");
            t.HasCheckConstraint("CK_StockBalances_Reserved_NonNegative", "[Reserved] >= 0");
            t.HasCheckConstraint("CK_StockBalances_Reserved_LessOrEqualOnHand", "[Reserved] <= [OnHand]");
            t.HasCheckConstraint("CK_StockBalances_Reserved_ZeroWhereNotAllowed", $"[LocationId] NOT IN ({reservedZeroIds}) OR [Reserved] = 0");
            t.HasCheckConstraint("CK_StockBalances_Location_HoldsBalance", $"[LocationId] IN ({balanceIds})");
        });
        b.HasKey(x => new { x.VariantId, x.Location });
        b.Property(x => x.VariantId).ValueGeneratedNever();
        b.Property(x => x.Location).HasColumnName("LocationId").HasConversion(StockConversions.LocationConverter).ValueGeneratedNever();
        b.Property(x => x.OnHand).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.Reserved).HasConversion(StockConversions.QuantityConverter).HasColumnType("decimal(18,3)").IsRequired();
        b.Property(x => x.RowVersion).IsRowVersion();

        b.HasOne<ProductVariant>().WithMany().HasForeignKey(x => x.VariantId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<StockLocation>().WithMany().HasForeignKey(x => x.Location).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.Location).HasDatabaseName("IX_StockBalances_LocationId");
    }
}

/// <summary>
/// Query-only projection of <c>StockBalances</c> with plain decimals (the entity's value-converted <c>Quantity</c> cannot be summed or
/// compared in SQL). Not part of the migrations (keyless, SQL-query mapped).
/// </summary>
internal sealed class StockBalanceReadRow
{
    public int VariantId { get; set; }
    public byte LocationId { get; set; }
    public decimal OnHand { get; set; }
    public decimal Reserved { get; set; }
}

internal sealed class StockBalanceReadRowConfiguration : IEntityTypeConfiguration<StockBalanceReadRow>
{
    public void Configure(EntityTypeBuilder<StockBalanceReadRow> b)
    {
        b.HasNoKey();
        b.ToSqlQuery("SELECT [VariantId], [LocationId], [OnHand], [Reserved] FROM [dbo].[StockBalances]");
        b.Property(x => x.OnHand).HasColumnType("decimal(18,3)");
        b.Property(x => x.Reserved).HasColumnType("decimal(18,3)");
    }
}
