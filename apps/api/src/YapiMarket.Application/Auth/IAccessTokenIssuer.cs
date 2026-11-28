namespace YapiMarket.Application.Auth;

/// <summary>
/// Port: mints the short-lived access JWT (ADR-038 D2). Implemented in the Api (HMAC-SHA256 with <c>kid</c>, <c>typ=at+jwt</c>,
/// claims <c>iss, aud, sub, sid, jti, iat, nbf, exp</c>; no roles, no PII). Pure CPU work, no I/O.
/// </summary>
public interface IAccessTokenIssuer
{
    /// <summary>
    /// Issues a token for <paramref name="userId"/> (<c>sub</c>) and <paramref name="sessionId"/> (<c>sid</c>), issued at
    /// <paramref name="issuedAt"/> (UTC), valid for <see cref="AuthSessionOptions.AccessTokenLifetime"/>. Returns the token and
    /// its exact expiry instant (<c>exp</c>).
    /// </summary>
    IssuedAccessToken Issue(Guid userId, Guid sessionId, DateTimeOffset issuedAt);
}
