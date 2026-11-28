namespace YapiMarket.Infrastructure.Identity;

/// <summary>Login channel. Informational only; never used for authorization (ADR-028). Stored as tinyint.</summary>
public enum AuthChannel : byte
{
    Web = 1,
    Mobile = 2,
}

/// <summary>Why a session was revoked (stored as varchar(32) text).</summary>
public enum SessionRevocationReason
{
    Logout,
    TokenReuse,
    UserDeactivated,
    PasswordChanged,
    AdminRevoked,
    Superseded,
}

/// <summary>
/// One server-side session per login (ADR-038). <see cref="Id"/> is the <c>sid</c> claim; for mobile it is also the
/// refresh-token family. Validated on every request (revoked / expired / user inactive). All instants are UTC (ADR-032).
/// Sessions are never hard-deleted except by a future cleanup job (FK from users is Restrict).
/// </summary>
public class AuthSession
{
    public const int DeviceLabelMaxLength = 100;
    public const int RevokedReasonMaxLength = 32;
    public const int CreatedIpMaxLength = 45;

    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public AuthChannel Channel { get; set; }
    public string? DeviceLabel { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset IdleExpiresAt { get; set; }
    public DateTimeOffset? AbsoluteExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public SessionRevocationReason? RevokedReason { get; set; }
    public Guid? RevokedByUserId { get; set; }
    public string? CreatedIp { get; set; }

    /// <summary>Users.SecurityStamp read at the password check; SessionValidator requires equality (ADR-055, closes ADR-038 F11). Creators must set it.</summary>
    public string UserSecurityStamp { get; set; } = string.Empty;

    /// <summary>SQL Server rowversion; optimistic concurrency token for mutable session state.</summary>
    public byte[] RowVersion { get; set; } = [];
}
