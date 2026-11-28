using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Infrastructure.Identity;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>Applied after <c>IdentityDbContext.OnModelCreating</c>: renames the Identity user table and tightens it (ADR-038 D8).</summary>
internal sealed class AppUserConfiguration : IEntityTypeConfiguration<AppUser>
{
    public void Configure(EntityTypeBuilder<AppUser> b)
    {
        b.ToTable("Users", t => t.HasCheckConstraint(
            "CK_Users_UserName_Format",
            // ASCII [a-z0-9._-], lower-case, 1..64 (D8). The hyphen must come first in the set: a trailing '-' is mis-parsed for nvarchar operands (rejects '-' and '_'). BIN2 makes the character range code-point based, so upper-case and non-ASCII are rejected.
            "LEN([UserName]) BETWEEN 1 AND 64 AND [UserName] COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^-a-z0-9._]%'"));

        b.Property(u => u.UserName).IsRequired().HasMaxLength(AppUser.UserNameMaxLength)
            .UseCollation(Collations.CodeNeutral);
        b.Property(u => u.NormalizedUserName).IsRequired().HasMaxLength(AppUser.UserNameMaxLength)
            .UseCollation(Collations.CodeNeutral);
        b.HasIndex(u => u.NormalizedUserName).IsUnique().HasDatabaseName("IX_Users_NormalizedUserName");

        // Email is optional and NOT unique (D8: no e-mail login).
        b.HasIndex(u => u.NormalizedEmail).IsUnique(false).HasDatabaseName("IX_Users_NormalizedEmail");

        b.Property(u => u.DisplayName).IsRequired().HasMaxLength(AppUser.DisplayNameMaxLength)
            .UseCollation(Collations.TurkishName);

        // Default true for raw inserts, but EF always sends the value (a CLR 'false' must not be replaced by the default).
        b.Property(u => u.IsActive).IsRequired().HasDefaultValue(true).ValueGeneratedNever();
        b.Property(u => u.CreatedAt).IsRequired();
        b.Property(u => u.DeactivatedAt);
        b.Property(u => u.MustChangePassword).IsRequired().HasDefaultValue(false).ValueGeneratedNever();
        // Admin-write ETag: bumped manually by admin writes only. Login bookkeeping must not touch it (a rowversion would go stale on every login attempt).
        b.Property(u => u.AdminVersion).IsRequired().HasDefaultValue(0).ValueGeneratedNever().IsConcurrencyToken();
    }
}
