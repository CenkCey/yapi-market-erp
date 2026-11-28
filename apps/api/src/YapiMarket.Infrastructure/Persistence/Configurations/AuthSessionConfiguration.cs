using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Infrastructure.Identity;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

internal sealed class AuthSessionConfiguration : IEntityTypeConfiguration<AuthSession>
{
    public void Configure(EntityTypeBuilder<AuthSession> b)
    {
        b.ToTable("AuthSessions", t =>
        {
            t.HasCheckConstraint("CK_AuthSessions_Channel", "[Channel] IN (1, 2)");
            t.HasCheckConstraint(
                "CK_AuthSessions_RevokedReason",
                "[RevokedReason] IS NULL OR [RevokedReason] IN ('Logout', 'TokenReuse', 'UserDeactivated', 'PasswordChanged', 'AdminRevoked', 'Superseded')");
            t.HasCheckConstraint(
                "CK_AuthSessions_Revocation_Consistent",
                "([RevokedAt] IS NULL AND [RevokedReason] IS NULL) OR ([RevokedAt] IS NOT NULL AND [RevokedReason] IS NOT NULL)");
        });
        b.HasKey(s => s.Id);
        b.Property(s => s.Id).ValueGeneratedNever(); // the application generates the sid

        b.Property(s => s.Channel).HasConversion<byte>().HasColumnType("tinyint").IsRequired();
        b.Property(s => s.DeviceLabel).HasMaxLength(AuthSession.DeviceLabelMaxLength);
        b.Property(s => s.CreatedAt).IsRequired();
        b.Property(s => s.LastSeenAt).IsRequired();
        b.Property(s => s.IdleExpiresAt).IsRequired();
        b.Property(s => s.RevokedReason).HasConversion<string>().HasMaxLength(AuthSession.RevokedReasonMaxLength)
            .IsUnicode(false);
        b.Property(s => s.CreatedIp).HasMaxLength(AuthSession.CreatedIpMaxLength); // IPv6 text max 45
        b.Property(s => s.UserSecurityStamp).IsRequired(); // same type as Users.SecurityStamp (nvarchar(max))
        b.Property(s => s.RowVersion).IsRowVersion();

        b.HasOne<AppUser>().WithMany().HasForeignKey(s => s.UserId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(s => s.RevokedByUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        // Active sessions per user (validator, deactivation, "sign out others").
        b.HasIndex(s => s.UserId).HasFilter("[RevokedAt] IS NULL").HasDatabaseName("IX_AuthSessions_UserId_Active");
        // Cleanup / expiry scans.
        b.HasIndex(s => s.IdleExpiresAt).HasDatabaseName("IX_AuthSessions_IdleExpiresAt");
    }
}
