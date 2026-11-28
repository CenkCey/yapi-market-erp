namespace YapiMarket.Application.Auth;

/// <summary>
/// Mobile sign-out by refresh token (contract <c>revokeToken</c>): revokes the session that owns the token (reason Logout), also
/// when the token was already consumed. The caller (Api) answers 204 in every case: this method returns nothing and discloses
/// nothing about whether the token was known. Infrastructure failures still propagate (500); they cannot be hidden.
/// </summary>
public sealed class RevokeToken(IAuthSessionStore sessions, ISecurityEventLog events, TimeProvider time)
{
    public async Task ExecuteAsync(string refreshToken, string? clientIp = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(refreshToken);
        var now = time.GetUtcNow();

        var revoked = await sessions.RevokeSessionByRefreshTokenAsync(refreshToken, SessionRevocationReason.Logout, now, cancellationToken);
        if (revoked is not null)
        {
            events.Write(new SecurityEvent(
                SecurityEventType.SessionRevoked, now, revoked.UserId, revoked.SessionId, AuthChannel.Mobile,
                SessionRevocationReason.Logout, AuthInput.ClientIp(clientIp)));
        }
    }
}
