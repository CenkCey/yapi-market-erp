using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Infrastructure.Identity;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>Renames the Identity role table and seeds the five fixed roles (ADR-026; reference data, not demo data).</summary>
internal sealed class AppRoleConfiguration : IEntityTypeConfiguration<AppRole>
{
    public void Configure(EntityTypeBuilder<AppRole> b)
    {
        b.ToTable("Roles");
        b.Property(r => r.Name).IsRequired().HasMaxLength(64).UseCollation(Collations.CodeNeutral);
        b.Property(r => r.NormalizedName).IsRequired().HasMaxLength(64).UseCollation(Collations.CodeNeutral);
        b.HasIndex(r => r.NormalizedName).IsUnique().HasDatabaseName("IX_Roles_NormalizedName");

        b.HasData(AppRoles.All.Select(r => new AppRole
        {
            Id = r.Id,
            Name = r.Name,
            NormalizedName = AppRoles.Normalize(r.Name),
            ConcurrencyStamp = AppRoles.SeedConcurrencyStamp(r.Id),
        }));
    }
}
