using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using YapiMarket.Infrastructure.Audit;
using YapiMarket.Infrastructure.Identity;

namespace YapiMarket.Infrastructure.Persistence.Configurations;

/// <summary>Append-only audit log (ADR-055). The trigger is created by the migration SQL (EF only records it); layers: trigger, write guard, grants v12.</summary>
internal sealed class AuditEventConfiguration : IEntityTypeConfiguration<AuditEvent>
{
    public const string AppendOnlyTrigger = "TR_AuditEvents_AppendOnly";

    public void Configure(EntityTypeBuilder<AuditEvent> b)
    {
        b.ToTable("AuditEvents", t =>
        {
            t.HasTrigger(AppendOnlyTrigger);
            t.HasCheckConstraint("CK_AuditEvents_Changes_Json", "ISJSON([Changes]) = 1");
            t.HasCheckConstraint("CK_AuditEvents_OccurredAt_Utc", "DATEPART(TZoffset, [OccurredAt]) = 0");
        });
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).UseIdentityColumn().ValueGeneratedOnAdd();
        b.Property(x => x.OccurredAt).HasDefaultValueSql("SYSUTCDATETIME()").ValueGeneratedOnAdd();
        b.Property(x => x.EventType).IsRequired().HasMaxLength(64).IsUnicode(false);
        b.Property(x => x.EntityType).IsRequired().HasMaxLength(32).IsUnicode(false);
        b.Property(x => x.EntityId).IsRequired().HasMaxLength(64).IsUnicode(false);
        b.Property(x => x.Changes).IsRequired().HasColumnType("nvarchar(max)").HasDefaultValue("[]");
        b.Property(x => x.TraceId).HasMaxLength(64).IsUnicode(false);

        b.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ActorUserId).IsRequired(false).OnDelete(DeleteBehavior.Restrict);

        b.HasIndex(x => new { x.EntityType, x.EntityId, x.Id }).HasDatabaseName("IX_AuditEvents_EntityType_EntityId_Id");
        b.HasIndex(x => new { x.ActorUserId, x.Id }).HasDatabaseName("IX_AuditEvents_ActorUserId_Id");
        b.HasIndex(x => new { x.EventType, x.Id }).HasDatabaseName("IX_AuditEvents_EventType_Id");
    }
}
