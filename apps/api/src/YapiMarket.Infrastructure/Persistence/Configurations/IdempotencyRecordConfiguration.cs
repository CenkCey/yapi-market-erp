using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Stock;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// Stored outcome of a successful idempotent POST (ADR-040 D6). Written inside the command transaction, so a row exists if and only if the
/// command committed. Retained at least 7 days (no cleanup job in the MVP). The key is case-sensitive (binary collation).
/// </summary>
internal sealed class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> b)
    {
        b.ToTable("IdempotencyRecords", t =>
        {
            t.HasCheckConstraint("CK_IdempotencyRecords_Key_Length", "LEN([IdempotencyKey]) BETWEEN 1 AND 128");
            t.HasCheckConstraint("CK_IdempotencyRecords_ResponseStatusCode", "[ResponseStatusCode] BETWEEN 100 AND 599");
            t.HasCheckConstraint("CK_IdempotencyRecords_CreatedAt_Utc", "DATEPART(TZoffset, [CreatedAt]) = 0");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).HasColumnName("IdempotencyRecordId").UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.UserId).IsRequired();
        b.Property(x => x.Operation).IsRequired().HasMaxLength(IdempotencyRecord.OperationMaxLength).IsUnicode(false);
        b.Property(x => x.Key).HasColumnName("IdempotencyKey").IsRequired().HasMaxLength(IdempotencyRecord.KeyMaxLength).IsUnicode(false)
            .UseCollation("Latin1_General_100_BIN2");
        b.Property(x => x.RequestHash).IsRequired().HasMaxLength(IdempotencyRecord.RequestHashLength).IsFixedLength().IsUnicode(false);
        b.Property(x => x.ResponseStatusCode).IsRequired();
        b.Property(x => x.ResponseContentType).HasMaxLength(IdempotencyRecord.ContentTypeMaxLength).IsUnicode(false);
        b.Property(x => x.ResponseBody).IsRequired();
        b.Property(x => x.ResponseETag).HasMaxLength(IdempotencyRecord.ETagMaxLength).IsUnicode(false);
        b.Property(x => x.CreatedAt).IsRequired();

        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId).IsRequired().OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => new { x.UserId, x.Operation, x.Key }).IsUnique().HasDatabaseName("UX_IdempotencyRecords_User_Operation_Key");
        b.HasIndex(x => x.CreatedAt).HasDatabaseName("IX_IdempotencyRecords_CreatedAt");
    }
}
