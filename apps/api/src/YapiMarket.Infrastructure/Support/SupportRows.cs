namespace YapiMarket.Infrastructure.Support;

/// <summary>Support request (ADR-057, schema support). RequesterUserId is never readable by the platform principal (column-level grants, views omit it).
/// Status/Category/Priority are varchar with CHECK constraints; the state machine lives in the application layer (P2). Version is the ETag, incremented by every transition.</summary>
public class SupportRequestRow
{
    public Guid Id { get; set; }
    /// <summary>Human-readable number, assigned by the database (IDENTITY).</summary>
    public int Number { get; private set; }
    public Guid RequesterUserId { get; set; }
    public string RequesterDisplayName { get; set; } = string.Empty;
    /// <summary>Comma-separated role names at submit time (snapshot).</summary>
    public string RequesterRoles { get; set; } = string.Empty;
    public string Category { get; set; } = "OTHER";
    public string Priority { get; set; } = "NORMAL";
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = "OPEN";
    public int Version { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string ClientChannel { get; set; } = "web";
    public string? AppVersion { get; set; }
    /// <summary>Route template only, never a query string.</summary>
    public string? Route { get; set; }
    public string? LastTraceId { get; set; }
}

/// <summary>Append-only message. Exactly one author id is set, matching AuthorRealm (COMPANY: AuthorUserId, PLATFORM: AuthorPlatformUserId).</summary>
public class SupportMessageRow
{
    public long Id { get; private set; }
    public Guid RequestId { get; set; }
    public string AuthorRealm { get; set; } = "COMPANY";
    public Guid? AuthorUserId { get; set; }
    public Guid? AuthorPlatformUserId { get; set; }
    public string AuthorDisplayName { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Append-only lifecycle event; the support actions log the Manager can read.</summary>
public class SupportEventRow
{
    public long Id { get; private set; }
    public Guid RequestId { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string? FromStatus { get; set; }
    public string? ToStatus { get; set; }
    /// <summary>Only for PRIORITY_CHANGED (both set); null otherwise (ADR-057 priority event).</summary>
    public string? FromPriority { get; set; }
    public string? ToPriority { get; set; }
    public string ActorRealm { get; set; } = "COMPANY";
    public Guid? ActorUserId { get; set; }
    public Guid? ActorPlatformUserId { get; set; }
    public string ActorDisplayName { get; set; } = string.Empty;
    public string? TraceId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>Vendor admin identity (schema platform), never joined to dbo.Users. Single role SupportAgent for now.</summary>
public class PlatformUserRow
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
    // ADR-057 P3 MFA: protected (IDataProtector) secret bytes, never serialized or logged.
    public byte[]? TotpSecretProtected { get; set; }
    public byte[]? PendingTotpSecretProtected { get; set; }
    public DateTimeOffset? PendingTotpExpiresAt { get; set; }
    public DateTimeOffset? MfaEnabledAt { get; set; }
    public long? LastTotpTimeStep { get; set; }
    public Guid? RecoveryBatchId { get; set; }
}

public class PlatformMfaChallengeRow
{
    public Guid Id { get; set; }
    public Guid PlatformUserId { get; set; }
    public string UserSecurityStamp { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
    public byte FailedAttempts { get; set; }
}

public class PlatformRecoveryCodeRow
{
    public long Id { get; set; }
    public Guid PlatformUserId { get; set; }
    public Guid BatchId { get; set; }
    public byte[] CodeHash { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}

public class PlatformSessionRow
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
