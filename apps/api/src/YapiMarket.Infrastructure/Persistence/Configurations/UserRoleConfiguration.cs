using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Infrastructure.Identity;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>
/// User/role assignment table. PK (UserId, RoleId) comes from Identity. Role FK is Restrict (the five roles are fixed
/// reference data; deleting one must not silently strip assignments). The user FK keeps Identity's cascade: role
/// assignments carry no history, and users with sessions cannot be deleted anyway (sessions are Restrict).
/// </summary>
internal sealed class UserRoleConfiguration : IEntityTypeConfiguration<IdentityUserRole<Guid>>
{
    public void Configure(EntityTypeBuilder<IdentityUserRole<Guid>> b)
    {
        b.ToTable("UserRoles");
        b.HasOne<AppRole>().WithMany().HasForeignKey(ur => ur.RoleId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(ur => ur.UserId).IsRequired().OnDelete(DeleteBehavior.Cascade);
    }
}
