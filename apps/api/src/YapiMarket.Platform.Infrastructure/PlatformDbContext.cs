using Microsoft.EntityFrameworkCore;

namespace YapiMarket.Platform.Infrastructure;

// ---- Read side: ONLY the platform views (no requester id, no user columns). Keyless. ----

public sealed class SupportRequestView
{
    public Guid Id { get; init; }
    public int Number { get; init; }
    public string RequesterDisplayName { get; init; } = string.Empty;
    public string RequesterRoles { get; init; } = string.Empty;
    public string Category { get; init; } = string.Empty;
    public string Priority { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public int Version { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public string ClientChannel { get; init; } = string.Empty;
    public string? AppVersion { get; init; }
    public string? Route { get; init; }
    public string? LastTraceId { get; init; }
}

public sealed class SupportMessageView
{
    public long Id { get; init; }
    public Guid RequestId { get; init; }
    public string AuthorRealm { get; init; } = string.Empty;
    public Guid? AuthorPlatformUserId { get; init; }
    public string AuthorDisplayName { get; init; } = string.Empty;
    public string Body { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed class SupportEventView
{
    public long Id { get; init; }
    public Guid RequestId { get; init; }
    public string EventType { get; init; } = string.Empty;
    public string? FromStatus { get; init; }
    public string? ToStatus { get; init; }
    public string? FromPriority { get; init; }
    public string? ToPriority { get; init; }
    public string ActorRealm { get; init; } = string.Empty;
    public Guid? ActorPlatformUserId { get; init; }
    public string ActorDisplayName { get; init; } = string.Empty;
    public string? TraceId { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
}

// ---- Write side: insert-only rows and the column-limited request update (grants v14). ----

/// <summary>Insert-only mapping of support.SupportMessages (PLATFORM rows only; the trigger refuses COMPANY rows for this principal). Never queried.</summary>
public sealed class SupportMessageInsert
{
    public long Id { get; private set; }
    public Guid RequestId { get; set; }
    public string AuthorRealm { get; set; } = "PLATFORM";
    public Guid AuthorPlatformUserId { get; set; }
    public string AuthorDisplayName { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class SupportEventInsert
{
    public long Id { get; private set; }
    public Guid RequestId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string? FromStatus { get; set; }
    public string? ToStatus { get; set; }
    public string? FromPriority { get; set; }
    public string? ToPriority { get; set; }
    public string ActorRealm { get; set; } = "PLATFORM";
    public Guid ActorPlatformUserId { get; set; }
    public string ActorDisplayName { get; set; } = string.Empty;
    public string? TraceId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>Only the four columns the platform principal may UPDATE, plus the key. Used with ExecuteUpdate; never inserted.</summary>
public sealed class SupportRequestWrite
{
    public Guid Id { get; init; }
    public string Status { get; init; } = string.Empty;
    public string Priority { get; init; } = string.Empty;
    public int Version { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

// ---- Identity ----

public sealed class PlatformUser
{
    public Guid Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string NormalizedUserName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string SecurityStamp { get; set; } = string.Empty;
    public string Role { get; set; } = "SupportAgent";
    public bool IsActive { get; set; } = true;
    public bool MustChangePassword { get; set; } = true;
    public int AccessFailedCount { get; set; }
    public DateTimeOffset? LockoutEnd { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public byte[] RowVersion { get; set; } = [];
    // ADR-057 P3 MFA (protected secret bytes: never serialize or log).
    public byte[]? TotpSecretProtected { get; set; }
    public byte[]? PendingTotpSecretProtected { get; set; }
    public DateTimeOffset? PendingTotpExpiresAt { get; set; }
    public DateTimeOffset? MfaEnabledAt { get; set; }
    public long? LastTotpTimeStep { get; set; }
    public Guid? RecoveryBatchId { get; set; }
}

public sealed class PlatformMfaChallenge
{
    public Guid Id { get; set; }
    public Guid PlatformUserId { get; set; }
    public string UserSecurityStamp { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public byte FailedAttempts { get; set; }
}

public sealed class PlatformRecoveryCode
{
    public long Id { get; set; }
    public Guid PlatformUserId { get; set; }
    public Guid BatchId { get; set; }
    public byte[] CodeHash { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}

public sealed class PlatformSession
{
    public Guid Id { get; set; }
    public Guid PlatformUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset IdleExpiresAt { get; set; }
    public DateTimeOffset AbsoluteExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedReason { get; set; }
    public string UserSecurityStamp { get; set; } = string.Empty;
    public byte[] RowVersion { get; set; } = [];
}

/// <summary>
/// Context of the vendor host (ADR-057 P3). Maps ONLY schemas <c>platform</c> and <c>support</c>, and in <c>support</c> only what grants v14 allows: the
/// platform views for reading, insert-only messages and events, and the five request columns for the guarded UPDATE. It has no property for
/// RequesterUserId, AuthorUserId or ActorUserId, so no query can even name them. No migrations: the schema belongs to YapiMarket.Infrastructure.
/// </summary>
public sealed class PlatformDbContext(DbContextOptions<PlatformDbContext> options) : DbContext(options)
{
    public DbSet<SupportRequestView> RequestViews => Set<SupportRequestView>();
    public DbSet<SupportMessageView> MessageViews => Set<SupportMessageView>();
    public DbSet<SupportEventView> EventViews => Set<SupportEventView>();
    public DbSet<SupportMessageInsert> MessageInserts => Set<SupportMessageInsert>();
    public DbSet<SupportEventInsert> EventInserts => Set<SupportEventInsert>();
    public DbSet<SupportRequestWrite> RequestWrites => Set<SupportRequestWrite>();
    public DbSet<PlatformUser> PlatformUsers => Set<PlatformUser>();
    public DbSet<PlatformSession> Sessions => Set<PlatformSession>();
    public DbSet<PlatformMfaChallenge> MfaChallenges => Set<PlatformMfaChallenge>();
    public DbSet<PlatformRecoveryCode> RecoveryCodes => Set<PlatformRecoveryCode>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<SupportRequestView>(e =>
        {
            e.HasNoKey();
            e.ToView("SupportRequestsView", "platform");
            e.Property(x => x.RequesterRoles).IsUnicode(false);
            e.Property(x => x.Category).IsUnicode(false);
            e.Property(x => x.Priority).IsUnicode(false);
            e.Property(x => x.Status).IsUnicode(false);
            e.Property(x => x.ClientChannel).IsUnicode(false);
            e.Property(x => x.AppVersion).IsUnicode(false);
            e.Property(x => x.Route).IsUnicode(false);
            e.Property(x => x.LastTraceId).IsUnicode(false);
        });
        b.Entity<SupportMessageView>(e =>
        {
            e.HasNoKey();
            e.ToView("SupportMessagesView", "platform");
            e.Property(x => x.AuthorRealm).IsUnicode(false);
        });
        b.Entity<SupportEventView>(e =>
        {
            e.HasNoKey();
            e.ToView("SupportEventsView", "platform");
            e.Property(x => x.EventType).IsUnicode(false);
            e.Property(x => x.FromStatus).IsUnicode(false);
            e.Property(x => x.ToStatus).IsUnicode(false);
            e.Property(x => x.FromPriority).IsUnicode(false);
            e.Property(x => x.ToPriority).IsUnicode(false);
            e.Property(x => x.ActorRealm).IsUnicode(false);
            e.Property(x => x.TraceId).IsUnicode(false);
        });

        b.Entity<SupportMessageInsert>(e =>
        {
            e.ToTable("SupportMessages", "support", t => t.HasTrigger("TR_SupportMessages_AppendOnly"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.AuthorRealm).IsUnicode(false).HasMaxLength(16);
            e.Property(x => x.AuthorDisplayName).HasMaxLength(200);
            e.Property(x => x.Body).HasMaxLength(4000);
        });
        b.Entity<SupportEventInsert>(e =>
        {
            e.ToTable("SupportEvents", "support", t => t.HasTrigger("TR_SupportEvents_AppendOnly"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.EventType).IsUnicode(false).HasMaxLength(32);
            e.Property(x => x.FromStatus).IsUnicode(false).HasMaxLength(24);
            e.Property(x => x.ToStatus).IsUnicode(false).HasMaxLength(24);
            e.Property(x => x.FromPriority).IsUnicode(false).HasMaxLength(16);
            e.Property(x => x.ToPriority).IsUnicode(false).HasMaxLength(16);
            e.Property(x => x.ActorRealm).IsUnicode(false).HasMaxLength(16);
            e.Property(x => x.ActorDisplayName).HasMaxLength(200);
            e.Property(x => x.TraceId).IsUnicode(false).HasMaxLength(64);
        });
        b.Entity<SupportRequestWrite>(e =>
        {
            e.ToTable("SupportRequests", "support");
            e.HasKey(x => x.Id);
            e.Property(x => x.Status).IsUnicode(false).HasMaxLength(24);
            e.Property(x => x.Priority).IsUnicode(false).HasMaxLength(16);
        });

        b.Entity<PlatformUser>(e =>
        {
            e.ToTable("PlatformUsers", "platform");
            e.HasKey(x => x.Id);
            e.Property(x => x.UserName).HasMaxLength(64);
            e.Property(x => x.NormalizedUserName).HasMaxLength(64);
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.Property(x => x.PasswordHash).IsUnicode(false).HasMaxLength(256);
            e.Property(x => x.SecurityStamp).IsUnicode(false).HasMaxLength(64);
            e.Property(x => x.Role).IsUnicode(false).HasMaxLength(32);
            e.Property(x => x.RowVersion).IsRowVersion();
            e.Property(x => x.TotpSecretProtected).HasColumnType("varbinary(512)");
            e.Property(x => x.PendingTotpSecretProtected).HasColumnType("varbinary(512)");
        });
        b.Entity<PlatformMfaChallenge>(e =>
        {
            e.ToTable("PlatformMfaChallenges", "platform");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.UserSecurityStamp).IsUnicode(false).HasMaxLength(64);
        });
        b.Entity<PlatformRecoveryCode>(e =>
        {
            e.ToTable("PlatformRecoveryCodes", "platform", t => t.HasTrigger("TR_PlatformRecoveryCodes_UseOnce"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.CodeHash).HasColumnType("binary(32)");
        });
        b.Entity<PlatformSession>(e =>
        {
            e.ToTable("PlatformSessions", "platform");
            e.HasKey(x => x.Id);
            e.Property(x => x.RevokedReason).IsUnicode(false).HasMaxLength(32);
            e.Property(x => x.UserSecurityStamp).IsUnicode(false).HasMaxLength(64);
            e.Property(x => x.RowVersion).IsRowVersion();
        });
    }
}
