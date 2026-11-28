namespace YapiMarket.Application.Auth;

/// <summary>
/// Login channel. Informational only; never used for authorization (ADR-028). Infrastructure maps it to the tinyint column
/// (<c>Web = 1</c>, <c>Mobile = 2</c>; the numeric values are identical to the P2 entity enum).
/// </summary>
public enum AuthChannel : byte
{
    Web = 1,
    Mobile = 2,
}

/// <summary>
/// Why a session was revoked. Same six members and names as the P2 entity enum so that Infrastructure can map by name
/// into the varchar(32) column. This Application enum exists because Application must not reference Infrastructure.
/// </summary>
public enum SessionRevocationReason
{
    Logout,
    TokenReuse,
    UserDeactivated,
    PasswordChanged,
    AdminRevoked,
    Superseded,
}
