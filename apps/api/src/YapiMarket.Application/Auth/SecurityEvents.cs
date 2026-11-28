namespace YapiMarket.Application.Auth;

/// <summary>Security event vocabulary (ADR-038 D15). A closed enum on purpose: events carry no free text.</summary>
public enum SecurityEventType
{
    LoginSucceeded,

    /// <summary>Unknown user, wrong password or locked account (deliberately not distinguishable, D6).</summary>
    LoginFailedInvalidCredentials,

    /// <summary>Correct password on a deactivated account.</summary>
    LoginFailedAccountDisabled,

    /// <summary>Raised by the <see cref="IUserAuthenticator"/> implementation when a failed attempt starts a lockout (not by the use cases).</summary>
    AccountLockedOut,

    SessionRevoked,
    TokenRefreshed,

    /// <summary>Refresh refused (unknown, expired, revoked session, inactive user).</summary>
    RefreshRejected,

    /// <summary>A consumed refresh token was presented while its session was active; the session was revoked (reason TokenReuse).</summary>
    RefreshTokenReuseDetected,

    /// <summary>A cookie-authenticated or login request failed the antiforgery check (403 CSRF_TOKEN_INVALID). Emitted by the Api.</summary>
    CsrfRejected,

    /// <summary>A request was refused by the per-IP rate limiter (429 RATE_LIMITED). Emitted by the Api.</summary>
    RateLimitRejected,
}

/// <summary>The auth operations (contract operationIds) an event can refer to: a fixed vocabulary taken from endpoint routing metadata, never request text.</summary>
public enum SecurityOperation
{
    GetCsrfToken,
    Login,
    Logout,
    IssueToken,
    RefreshToken,
    RevokeToken,
    GetCurrentUser,
}

/// <summary>
/// One structured security event. Deliberately contains NO secret-capable members: no password, token, hash, cookie, header, body
/// and no user name (a mistyped password is often typed into the user name field). The only string is the client IP; the operation is a fixed enum.
/// </summary>
public sealed record SecurityEvent(
    SecurityEventType Type,
    DateTimeOffset OccurredAt,
    Guid? UserId = null,
    Guid? SessionId = null,
    AuthChannel? Channel = null,
    SessionRevocationReason? RevocationReason = null,
    string? ClientIp = null,
    SecurityOperation? Operation = null);

/// <summary>Port: security event sink. Implemented with <c>ILogger</c> structured logging (D15); a database table may follow later.</summary>
public interface ISecurityEventLog
{
    /// <summary>Must not throw and must not block the request on I/O failures; must never add secrets to the output.</summary>
    void Write(SecurityEvent securityEvent);
}
