using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Infrastructure.Identity;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// SessionId FK is Restrict: sessions and their token chains are security audit evidence and are never hard-deleted
/// except by an explicit future cleanup job, which must delete tokens first and sessions second (one extra statement
/// that protects against accidental cascades). ReplacedById is a self FK with no cascade.
/// </summary>
internal sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> b)
    {
        b.ToTable("RefreshTokens");
        b.HasKey(t => t.Id);
        b.Property(t => t.Id).ValueGeneratedOnAdd(); // bigint identity

        // SHA-256 only (T6): exactly 32 bytes, never the plaintext token.
        b.Property(t => t.TokenHash).IsRequired().HasColumnType("binary(32)");
        b.Property(t => t.IssuedAt).IsRequired();
        b.Property(t => t.ExpiresAt).IsRequired();

        b.HasOne<AuthSession>().WithMany().HasForeignKey(t => t.SessionId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<RefreshToken>().WithMany().HasForeignKey(t => t.ReplacedById).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(t => t.TokenHash).IsUnique().HasDatabaseName("IX_RefreshTokens_TokenHash");
        b.HasIndex(t => t.SessionId).HasDatabaseName("IX_RefreshTokens_SessionId");
    }
}
