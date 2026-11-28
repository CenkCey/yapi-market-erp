using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Infrastructure.Identity;
using YapiMarket.Infrastructure.Support;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>ADR-057: schemas support and platform. Append-only triggers and the platform views are created by the migration SQL.</summary>
internal sealed class SupportRequestConfiguration : IEntityTypeConfiguration<SupportRequestRow>
{
    public void Configure(EntityTypeBuilder<SupportRequestRow> b)
    {
        b.ToTable("SupportRequests", "support", t =>
        {
            t.HasCheckConstraint("CK_SupportRequests_Category", "[Category] IN ('ERROR', 'QUESTION', 'REQUEST', 'OTHER')");
            t.HasCheckConstraint("CK_SupportRequests_Priority", "[Priority] IN ('LOW', 'NORMAL', 'HIGH')");
            t.HasCheckConstraint("CK_SupportRequests_Status", "[Status] IN ('OPEN', 'IN_PROGRESS', 'WAITING_ON_CUSTOMER', 'RESOLVED', 'CLOSED')");
            t.HasCheckConstraint("CK_SupportRequests_ClientChannel", "[ClientChannel] IN ('web', 'mobile')");
            t.HasCheckConstraint("CK_SupportRequests_Title_Length", "LEN([Title]) BETWEEN 1 AND 120");
            t.HasCheckConstraint("CK_SupportRequests_Route_NoQuery", "[Route] IS NULL OR ([Route] NOT LIKE '%?%' AND [Route] NOT LIKE '%#%')");
            t.HasCheckConstraint("CK_SupportRequests_Version_Positive", "[Version] >= 1");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Number).UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.RequesterDisplayName).IsRequired().HasMaxLength(200);
        b.Property(x => x.RequesterRoles).IsRequired().HasMaxLength(200).IsUnicode(false);
        b.Property(x => x.Category).IsRequired().HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.Priority).IsRequired().HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.Title).IsRequired().HasMaxLength(120);
        b.Property(x => x.Status).IsRequired().HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.Version).IsConcurrencyToken(); // ETag; the application increments it on every change
        b.Property(x => x.ClientChannel).IsRequired().HasMaxLength(8).IsUnicode(false);
        b.Property(x => x.AppVersion).HasMaxLength(32).IsUnicode(false);
        b.Property(x => x.Route).HasMaxLength(200).IsUnicode(false);
        b.Property(x => x.LastTraceId).HasMaxLength(64).IsUnicode(false);

        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.RequesterUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.Number).IsUnique().HasDatabaseName("UX_SupportRequests_Number");
        b.HasIndex(x => new { x.RequesterUserId, x.CreatedAt }).HasDatabaseName("IX_SupportRequests_RequesterUserId_CreatedAt");
        b.HasIndex(x => new { x.Status, x.UpdatedAt }).HasDatabaseName("IX_SupportRequests_Status_UpdatedAt");
    }
}

internal sealed class SupportMessageConfiguration : IEntityTypeConfiguration<SupportMessageRow>
{
    public const string AppendOnlyTrigger = "TR_SupportMessages_AppendOnly";

    public void Configure(EntityTypeBuilder<SupportMessageRow> b)
    {
        b.ToTable("SupportMessages", "support", t =>
        {
            t.HasTrigger(AppendOnlyTrigger);
            t.HasCheckConstraint("CK_SupportMessages_Realm_Author", "([AuthorRealm] = 'COMPANY' AND [AuthorUserId] IS NOT NULL AND [AuthorPlatformUserId] IS NULL) OR ([AuthorRealm] = 'PLATFORM' AND [AuthorPlatformUserId] IS NOT NULL AND [AuthorUserId] IS NULL)");
            t.HasCheckConstraint("CK_SupportMessages_Body_Length", "LEN([Body]) BETWEEN 1 AND 4000");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.AuthorRealm).IsRequired().HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.AuthorDisplayName).IsRequired().HasMaxLength(200);
        b.Property(x => x.Body).IsRequired().HasMaxLength(4000);

        b.HasOne<SupportRequestRow>().WithMany().HasForeignKey(x => x.RequestId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.AuthorUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PlatformUserRow>().WithMany().HasForeignKey(x => x.AuthorPlatformUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.RequestId, x.Id }).HasDatabaseName("IX_SupportMessages_RequestId_Id");
    }
}

internal sealed class SupportEventConfiguration : IEntityTypeConfiguration<SupportEventRow>
{
    public const string AppendOnlyTrigger = "TR_SupportEvents_AppendOnly";

    public void Configure(EntityTypeBuilder<SupportEventRow> b)
    {
        b.ToTable("SupportEvents", "support", t =>
        {
            t.HasTrigger(AppendOnlyTrigger);
            t.HasCheckConstraint("CK_SupportEvents_Realm_Actor", "([ActorRealm] = 'COMPANY' AND [ActorUserId] IS NOT NULL AND [ActorPlatformUserId] IS NULL) OR ([ActorRealm] = 'PLATFORM' AND [ActorPlatformUserId] IS NOT NULL AND [ActorUserId] IS NULL)");
            t.HasCheckConstraint("CK_SupportEvents_FromPriority", "[FromPriority] IS NULL OR [FromPriority] IN ('LOW', 'NORMAL', 'HIGH')");
            t.HasCheckConstraint("CK_SupportEvents_ToPriority", "[ToPriority] IS NULL OR [ToPriority] IN ('LOW', 'NORMAL', 'HIGH')");
            t.HasCheckConstraint("CK_SupportEvents_Priority_Pair", "([EventType] = 'PRIORITY_CHANGED' AND [FromPriority] IS NOT NULL AND [ToPriority] IS NOT NULL) OR ([EventType] <> 'PRIORITY_CHANGED' AND [FromPriority] IS NULL AND [ToPriority] IS NULL)");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.FromPriority).HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.ToPriority).HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.EventType).IsRequired().HasMaxLength(32).IsUnicode(false);
        b.Property(x => x.FromStatus).HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.ToStatus).HasMaxLength(24).IsUnicode(false);
        b.Property(x => x.ActorRealm).IsRequired().HasMaxLength(16).IsUnicode(false);
        b.Property(x => x.ActorDisplayName).IsRequired().HasMaxLength(200);
        b.Property(x => x.TraceId).HasMaxLength(64).IsUnicode(false);

        b.HasOne<SupportRequestRow>().WithMany().HasForeignKey(x => x.RequestId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ActorUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PlatformUserRow>().WithMany().HasForeignKey(x => x.ActorPlatformUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.RequestId, x.Id }).HasDatabaseName("IX_SupportEvents_RequestId_Id");
    }
}

internal sealed class PlatformUserConfiguration : IEntityTypeConfiguration<PlatformUserRow>
{
    public void Configure(EntityTypeBuilder<PlatformUserRow> b)
    {
        b.ToTable("PlatformUsers", "platform", t =>
        {
            t.HasCheckConstraint("CK_PlatformUsers_Role", "[Role] IN ('SupportAgent')");
            t.HasCheckConstraint("CK_PlatformUsers_Mfa_Secret", "[MfaEnabledAt] IS NULL OR [TotpSecretProtected] IS NOT NULL");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.UserName).IsRequired().HasMaxLength(64);
        b.Property(x => x.NormalizedUserName).IsRequired().HasMaxLength(64);
        b.Property(x => x.DisplayName).IsRequired().HasMaxLength(200);
        b.Property(x => x.PasswordHash).IsRequired().HasMaxLength(256).IsUnicode(false);
        b.Property(x => x.SecurityStamp).IsRequired().HasMaxLength(64).IsUnicode(false);
        b.Property(x => x.Role).IsRequired().HasMaxLength(32).IsUnicode(false);
        b.Property(x => x.RowVersion).IsRowVersion();
        b.Property(x => x.TotpSecretProtected).HasColumnType("varbinary(512)");
        b.Property(x => x.PendingTotpSecretProtected).HasColumnType("varbinary(512)");
        b.HasIndex(x => x.NormalizedUserName).IsUnique().HasDatabaseName("UX_PlatformUsers_NormalizedUserName");
    }
}

internal sealed class PlatformSessionConfiguration : IEntityTypeConfiguration<PlatformSessionRow>
{
    public void Configure(EntityTypeBuilder<PlatformSessionRow> b)
    {
        b.ToTable("PlatformSessions", "platform");
        b.HasKey(x => x.Id);
        b.Property(x => x.RevokedReason).HasMaxLength(32).IsUnicode(false);
        b.Property(x => x.UserSecurityStamp).IsRequired().HasMaxLength(64).IsUnicode(false);
        b.Property(x => x.RowVersion).IsRowVersion();
        b.HasOne<PlatformUserRow>().WithMany().HasForeignKey(x => x.PlatformUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.PlatformUserId).HasDatabaseName("IX_PlatformSessions_PlatformUserId");
    }
}

/// <summary>ADR-057 P3: login challenge after a correct password. No DELETE grant, so rows accumulate (retention open).</summary>
internal sealed class PlatformMfaChallengeConfiguration : IEntityTypeConfiguration<PlatformMfaChallengeRow>
{
    public void Configure(EntityTypeBuilder<PlatformMfaChallengeRow> b)
    {
        b.ToTable("PlatformMfaChallenges", "platform");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.UserSecurityStamp).IsRequired().HasMaxLength(64).IsUnicode(false);
        b.HasOne<PlatformUserRow>().WithMany().HasForeignKey(x => x.PlatformUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.PlatformUserId).HasDatabaseName("IX_PlatformMfaChallenges_PlatformUserId");
    }
}

/// <summary>ADR-057 P3: hashed recovery codes; the trigger (created by the migration SQL) allows only UsedAt NULL to a value.</summary>
internal sealed class PlatformRecoveryCodeConfiguration : IEntityTypeConfiguration<PlatformRecoveryCodeRow>
{
    public const string UseOnceTrigger = "TR_PlatformRecoveryCodes_UseOnce";

    public void Configure(EntityTypeBuilder<PlatformRecoveryCodeRow> b)
    {
        b.ToTable("PlatformRecoveryCodes", "platform", t => t.HasTrigger(UseOnceTrigger));
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.CodeHash).IsRequired().HasColumnType("binary(32)");
        b.HasOne<PlatformUserRow>().WithMany().HasForeignKey(x => x.PlatformUserId).IsRequired().OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.PlatformUserId, x.CodeHash }).IsUnique().HasDatabaseName("UX_PlatformRecoveryCodes_User_Hash");
    }
}
